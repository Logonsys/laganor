using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Laganor.Core.Secrets;
using Laganor.Server.Hosting;

namespace Laganor.Server.Network;

public sealed record CertificateInfo(
    string Source,
    string Subject,
    string FingerprintSha256,
    DateTimeOffset NotBeforeUtc,
    DateTimeOffset NotAfterUtc,
    IReadOnlyList<string> Names);

public sealed class CertificateReloadOptions
{
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(30);
}

public sealed class PreparedCertificate : IDisposable
{
    internal PreparedCertificate(NetworkSettings settings, object? loaded, byte[]? newSelfSigned, CertificateInfo? info, string? inputFingerprint)
    {
        Settings = settings;
        Loaded = loaded;
        NewSelfSigned = newSelfSigned;
        Info = info;
        InputFingerprint = inputFingerprint;
    }

    public NetworkSettings Settings { get; }

    public CertificateInfo? Info { get; }

    internal object? Loaded { get; set; }

    internal byte[]? NewSelfSigned { get; private set; }

    internal string? InputFingerprint { get; }

    public void Dispose()
    {
        (Loaded as IDisposable)?.Dispose();
        Loaded = null;
        if (NewSelfSigned is not null)
        {
            CryptographicOperations.ZeroMemory(NewSelfSigned);
            NewSelfSigned = null;
        }
    }
}

public sealed partial class CertificateProvider : IDisposable
{
    public const string SelfSignedSecretName = "tls-self-signed";
    public const string SelfSignedSource = "self-signed";
    public const string ProvidedSource = "provided";
    public const byte EnvelopeVersion = 1;
    public static readonly TimeSpan SelfSignedLifetime = TimeSpan.FromDays(397);
    public static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    private const int MaxPasswordFileSize = 4096;

    private readonly NetworkRuntime _runtime;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly CertificateReloadOptions _reload;
    private readonly ILogger<CertificateProvider> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Loaded> _retired = [];
    private readonly Lock _gate = new();
    private Loaded? _current;
    private string? _inputFingerprint;
    private NetworkSettings? _provided;
    private Task? _polling;

    public CertificateProvider(
        NetworkRuntime runtime,
        IServiceProvider services,
        TimeProvider time,
        CertificateReloadOptions reload,
        ILogger<CertificateProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(reload);
        ArgumentNullException.ThrowIfNull(logger);

        _runtime = runtime;
        _services = services;
        _time = time;
        _reload = reload;
        _logger = logger;
    }

    public SslStreamCertificateContext? CurrentContext => Volatile.Read(ref _current)?.Context;

    public X509Certificate2? CurrentCertificate => Volatile.Read(ref _current)?.Certificate;

    public CertificateInfo? Info => Volatile.Read(ref _current)?.Info;

    private ISecretStore Secrets => _services.GetRequiredService<ISecretStore>();

    public static string Fingerprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return string.Join(':', Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256)).Chunk(2).Select(c => new string(c)));
    }

    public void Initialize()
    {
        using var prepared = Prepare(_runtime.Current);
        Activate(prepared);
    }

    public PreparedCertificate Prepare(NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        switch (settings.TlsMode)
        {
            case TlsMode.SelfSigned:
                var desired = DesiredNames(settings);
                var stored = TryLoadStoredSelfSigned(desired);
                if (stored is not null)
                {
                    return new PreparedCertificate(settings, stored, null, stored.Info, null);
                }

                var (created, envelope) = CreateSelfSigned(desired);
                return new PreparedCertificate(settings, created, envelope, created.Info, null);
            case TlsMode.Provided:
                var fingerprint = InputFingerprint(settings);
                var provided = LoadProvided(settings);
                return new PreparedCertificate(settings, provided, null, provided.Info, fingerprint);
            default:
                return new PreparedCertificate(settings, null, null, null, null);
        }
    }

    public void Activate(PreparedCertificate prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        lock (_gate)
        {
            if (prepared.NewSelfSigned is { } envelope)
            {
                Secrets.SetBytes(SelfSignedSecretName, envelope);
            }

            if (prepared.Settings.TlsMode == TlsMode.Provided)
            {
                _inputFingerprint = prepared.InputFingerprint;
                Volatile.Write(ref _provided, prepared.Settings);
                _polling ??= Task.Run(PollAsync);
            }
            else
            {
                Volatile.Write(ref _provided, null);
            }

            if (prepared.Loaded is Loaded loaded)
            {
                prepared.Loaded = null;
                Replace(loaded);
            }
            else if (prepared.Settings.TlsMode == TlsMode.None)
            {
                Retire();
            }
        }

        if (Info is { } info && prepared.Settings.TlsMode != TlsMode.None)
        {
            LogCertificate(info.Source, info.Subject, info.FingerprintSha256, info.NotAfterUtc);
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        try
        {
            _polling?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        _stopping.Dispose();
        Interlocked.Exchange(ref _current, null)?.Dispose();
        lock (_retired)
        {
            foreach (var retired in _retired)
            {
                retired.Dispose();
            }

            _retired.Clear();
        }
    }

    internal static IReadOnlyList<string> DesiredNames(NetworkSettings settings)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", IPAddress.Loopback.ToString(), IPAddress.IPv6Loopback.ToString() };
        if (settings.HostNames.Count > 0)
        {
            names.UnionWith(settings.HostNames);
        }
        else
        {
            names.Add(Environment.MachineName.ToLowerInvariant());
        }

        foreach (var endpoint in settings.Listen.Where(l => l.Address is not null && !l.IsAny))
        {
            names.Add(endpoint.Address!.ToString());
        }

        return [.. names];
    }

    private Loaded? TryLoadStoredSelfSigned(IReadOnlyList<string> desired)
    {
        var stored = Secrets.GetBytes(SelfSignedSecretName);
        if (stored is null)
        {
            return null;
        }

        try
        {
            if (TryOpenEnvelope(stored, out var certificateDer, out var privateKey))
            {
                var loaded = TryUseStored(certificateDer, privateKey, desired);
                CryptographicOperations.ZeroMemory(privateKey);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(stored);
        }

        LogRegenerating();
        return null;
    }

    private Loaded? TryUseStored(byte[] certificateDer, byte[] privateKey, IReadOnlyList<string> desired)
    {
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificateDer);
        var names = SubjectAlternativeNames(publicCertificate);
        var notAfter = new DateTimeOffset(publicCertificate.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        if (!names.SequenceEqual(desired, StringComparer.OrdinalIgnoreCase) || notAfter - _time.GetUtcNow() < RenewBefore)
        {
            return null;
        }

        return Build(SelfSignedSource, ServerCertificate(certificateDer, privateKey), []);
    }

    private (Loaded Loaded, byte[] Envelope) CreateSelfSigned(IReadOnlyList<string> names)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Laganor", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var address))
            {
                san.AddIpAddress(address);
            }
            else
            {
                san.AddDnsName(name);
            }
        }

        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        var now = _time.GetUtcNow();
        using var created = request.CreateSelfSigned(now.AddMinutes(-5), now + SelfSignedLifetime);
        var certificateDer = created.RawData;
        var privateKey = key.ExportPkcs8PrivateKey();
        try
        {
            var envelope = Envelope(certificateDer, privateKey);
            return (Build(SelfSignedSource, ServerCertificate(certificateDer, privateKey), []), envelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    private Loaded LoadProvided(NetworkSettings settings)
    {
        var path = settings.CertificatePath!;
        try
        {
            var password = ReadPassword(settings);
            var extension = Path.GetExtension(path).ToLowerInvariant();
            X509Certificate2 loaded;
            var chain = new X509Certificate2Collection();
            if (extension is ".pfx" or ".p12")
            {
                var collection = X509CertificateLoader.LoadPkcs12CollectionFromFile(path, password, X509KeyStorageFlags.DefaultKeySet);
                loaded = collection.FirstOrDefault(c => c.HasPrivateKey)
                    ?? throw Invalid($"The certificate file {path} holds no certificate with a private key.");
                foreach (var other in collection.Where(c => !ReferenceEquals(c, loaded)))
                {
                    chain.Add(other);
                }
            }
            else
            {
                var fromPem = password is null
                    ? X509Certificate2.CreateFromPemFile(path, settings.KeyPath)
                    : X509Certificate2.CreateFromEncryptedPemFile(path, password, settings.KeyPath);
                using (fromPem)
                {
                    loaded = Persistable(fromPem);
                }

                chain.ImportFromPemFile(path);
                foreach (var duplicate in chain.Where(c => c.Thumbprint == loaded.Thumbprint).ToList())
                {
                    chain.Remove(duplicate);
                    duplicate.Dispose();
                }
            }

            if (!loaded.HasPrivateKey)
            {
                loaded.Dispose();
                throw Invalid($"The certificate {path} has no private key.");
            }

            var notAfter = new DateTimeOffset(loaded.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            if (notAfter <= _time.GetUtcNow())
            {
                loaded.Dispose();
                throw Invalid($"The certificate {path} expired at {notAfter:O}.");
            }

            return Build(ProvidedSource, loaded, chain);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StartupException(StartupStage.Tls, ServerErrors.TlsCertificateMissing, $"The certificate files cannot be read ({ex.GetType().Name}).", ex);
        }
        catch (CryptographicException ex)
        {
            throw Invalid($"The certificate {path} or its key cannot be loaded ({ex.GetType().Name}).", ex);
        }
    }

    private static string? ReadPassword(NetworkSettings settings)
    {
        if (settings.PasswordFile is not { } file)
        {
            return null;
        }

        var info = new FileInfo(file);
        if (!info.Exists || info.Length > MaxPasswordFileSize)
        {
            throw new StartupException(StartupStage.Tls, ServerErrors.TlsCertificateMissing, $"The certificate password file {file} is missing or too large.");
        }

        return File.ReadAllText(file, Encoding.UTF8).TrimEnd('\r', '\n');
    }

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(_reload.PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token).ConfigureAwait(false))
            {
                ReloadIfChanged();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal void ReloadIfChanged()
    {
        if (Volatile.Read(ref _provided) is not { } settings)
        {
            return;
        }

        string fingerprint;
        try
        {
            fingerprint = InputFingerprint(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogReloadFailed(ex.GetType().Name);
            return;
        }

        if (fingerprint == _inputFingerprint)
        {
            return;
        }

        try
        {
            var loaded = LoadProvided(settings);
            lock (_gate)
            {
                if (!ReferenceEquals(Volatile.Read(ref _provided), settings))
                {
                    loaded.Dispose();
                    return;
                }

                _inputFingerprint = fingerprint;
                Replace(loaded);
            }

            LogCertificateReloaded(loaded.Info.Subject, loaded.Info.FingerprintSha256, loaded.Info.NotAfterUtc);
        }
        catch (StartupException ex)
        {
            LogReloadFailed(ex.Code);
        }
    }

    private static string InputFingerprint(NetworkSettings settings)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in new[] { settings.CertificatePath, settings.KeyPath, settings.PasswordFile })
        {
            if (file is null)
            {
                continue;
            }

            hash.AppendData(Encoding.UTF8.GetBytes(file));
            hash.AppendData(File.Exists(file) ? File.ReadAllBytes(file) : []);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private void Retire()
    {
        var previous = Interlocked.Exchange(ref _current, null);
        if (previous is not null)
        {
            lock (_retired)
            {
                _retired.Add(previous);
            }
        }
    }

    private void Replace(Loaded loaded)
    {
        var previous = Interlocked.Exchange(ref _current, loaded);
        if (previous is not null)
        {
            lock (_retired)
            {
                _retired.Add(previous);
            }
        }
    }

    private static Loaded Build(string source, X509Certificate2 certificate, X509Certificate2Collection chain)
    {
        var context = SslStreamCertificateContext.Create(certificate, chain, offline: true);
        var info = new CertificateInfo(
            source,
            certificate.Subject,
            Fingerprint(certificate),
            new DateTimeOffset(certificate.NotBefore.ToUniversalTime(), TimeSpan.Zero),
            new DateTimeOffset(certificate.NotAfter.ToUniversalTime(), TimeSpan.Zero),
            SubjectAlternativeNames(certificate));
        return new Loaded(certificate, chain, context, info);
    }

    private static X509Certificate2 ServerCertificate(byte[] certificateDer, byte[] privateKey)
    {
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(privateKey, out _);
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificateDer);
        using var withKey = publicCertificate.CopyWithPrivateKey(key);
        return Persistable(withKey);
    }

    private static X509Certificate2 Persistable(X509Certificate2 certificate)
    {
        var pfx = certificate.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private static List<string> SubjectAlternativeNames(X509Certificate2 certificate)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>())
        {
            names.UnionWith(extension.EnumerateDnsNames());
            names.UnionWith(extension.EnumerateIPAddresses().Select(a => a.ToString()));
        }

        return [.. names];
    }

    private static byte[] Envelope(byte[] certificateDer, byte[] privateKey)
    {
        var envelope = new byte[1 + 4 + certificateDer.Length + 4 + privateKey.Length];
        envelope[0] = EnvelopeVersion;
        BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(1), certificateDer.Length);
        certificateDer.CopyTo(envelope, 5);
        BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(5 + certificateDer.Length), privateKey.Length);
        privateKey.CopyTo(envelope, 9 + certificateDer.Length);
        return envelope;
    }

    private static bool TryOpenEnvelope(byte[] envelope, out byte[] certificateDer, out byte[] privateKey)
    {
        certificateDer = [];
        privateKey = [];
        if (envelope.Length < 9 || envelope[0] != EnvelopeVersion)
        {
            return false;
        }

        var certificateLength = BinaryPrimitives.ReadInt32BigEndian(envelope.AsSpan(1));
        if (certificateLength <= 0 || 5 + certificateLength + 4 > envelope.Length)
        {
            return false;
        }

        var keyLength = BinaryPrimitives.ReadInt32BigEndian(envelope.AsSpan(5 + certificateLength));
        if (keyLength <= 0 || 9 + certificateLength + keyLength != envelope.Length)
        {
            return false;
        }

        certificateDer = envelope.AsSpan(5, certificateLength).ToArray();
        privateKey = envelope.AsSpan(9 + certificateLength, keyLength).ToArray();
        return true;
    }

    private static StartupException Invalid(string message, Exception? inner = null)
        => new(StartupStage.Tls, ServerErrors.TlsCertificateInvalid, message, inner);

    [LoggerMessage(Level = LogLevel.Information, Message = "TLS certificate ({Source}) {Subject}, SHA-256 fingerprint {Fingerprint}, valid until {NotAfter:O}.")]
    private partial void LogCertificate(string source, string subject, string fingerprint, DateTimeOffset notAfter);

    [LoggerMessage(Level = LogLevel.Information, Message = "The provided TLS certificate changed and was reloaded: {Subject}, SHA-256 fingerprint {Fingerprint}, valid until {NotAfter:O}.")]
    private partial void LogCertificateReloaded(string subject, string fingerprint, DateTimeOffset notAfter);

    [LoggerMessage(Level = LogLevel.Error, Message = "The provided TLS certificate changed but could not be loaded ({Reason}); the previous certificate stays in use.")]
    private partial void LogReloadFailed(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The self-signed TLS certificate is missing, expiring or does not match the configured host names; generating a new one.")]
    private partial void LogRegenerating();

    private sealed class Loaded(X509Certificate2 certificate, X509Certificate2Collection chain, SslStreamCertificateContext context, CertificateInfo info) : IDisposable
    {
        public X509Certificate2 Certificate { get; } = certificate;

        public SslStreamCertificateContext Context { get; } = context;

        public CertificateInfo Info { get; } = info;

        public void Dispose()
        {
            Certificate.Dispose();
            foreach (var item in chain)
            {
                item.Dispose();
            }
        }
    }
}
