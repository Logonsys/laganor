using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Laganor.Storage.S3.Tests;

internal sealed class FakeS3Client : AmazonS3Client
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<int, byte[]>> _uploads = new(StringComparer.Ordinal);
    private int _uploadCounter;
    private int _activeParts;
    private int _maxActiveParts;

    public FakeS3Client()
        : base(
            new BasicAWSCredentials("fake-access-key", "fake-secret-key"),
            new AmazonS3Config { ServiceURL = "http:" + "/" + "/127.0.0.1:9", ForcePathStyle = true })
    {
    }

    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<PutObjectRequest> Puts { get; } = new();

    public ConcurrentQueue<InitiateMultipartUploadRequest> Initiated { get; } = new();

    public ConcurrentQueue<UploadPartRequest> Parts { get; } = new();

    public ConcurrentQueue<string> Aborted { get; } = new();

    public ConcurrentQueue<string> Completed { get; } = new();

    public List<MultipartUpload> Leftovers { get; } = [];

    public int ListUploadCalls { get; private set; }

    public bool IgnoresObjectLock { get; set; }

    public int MaxActiveParts => Volatile.Read(ref _maxActiveParts);

    public Func<int, CancellationToken, Task>? BeforePart { get; set; }

    public IReadOnlyCollection<string> OpenUploads => [.. _uploads.Keys];

    public override Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
    {
        var data = ReadAll(request.InputStream);
        Verify(data, request.ChecksumSHA256, request.MD5Digest);
        Puts.Enqueue(request);
        Objects[request.Key] = data;
        return Task.FromResult(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK, ETag = "\"etag\"" });
    }

    public override Task<InitiateMultipartUploadResponse> InitiateMultipartUploadAsync(
        InitiateMultipartUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        Initiated.Enqueue(request);
        var id = $"{request.Key}#{Interlocked.Increment(ref _uploadCounter)}";
        _uploads[id] = new ConcurrentDictionary<int, byte[]>();
        return Task.FromResult(new InitiateMultipartUploadResponse { UploadId = id, Key = request.Key, BucketName = request.BucketName });
    }

    public override async Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request, CancellationToken cancellationToken = default)
    {
        var active = Interlocked.Increment(ref _activeParts);
        try
        {
            var max = Volatile.Read(ref _maxActiveParts);
            while (active > max && Interlocked.CompareExchange(ref _maxActiveParts, active, max) != max)
            {
                max = Volatile.Read(ref _maxActiveParts);
            }

            var data = ReadAll(request.InputStream);
            if (BeforePart is { } before)
            {
                await before(request.PartNumber ?? 0, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Verify(data, request.ChecksumSHA256, request.MD5Digest);
            Parts.Enqueue(request);
            _uploads[request.UploadId][request.PartNumber ?? 0] = data;
            return new UploadPartResponse { ETag = $"\"part-{request.PartNumber}\"", PartNumber = request.PartNumber };
        }
        finally
        {
            Interlocked.Decrement(ref _activeParts);
        }
    }

    public override Task<CompleteMultipartUploadResponse> CompleteMultipartUploadAsync(
        CompleteMultipartUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!_uploads.TryRemove(request.UploadId, out var parts))
        {
            throw new AmazonS3Exception("no such upload", ErrorType.Sender, "NoSuchUpload", "r", HttpStatusCode.NotFound);
        }

        var numbers = request.PartETags.Select(p => p.PartNumber ?? 0).ToList();
        if (!numbers.SequenceEqual(numbers.Order()) || numbers.Count != parts.Count)
        {
            throw new AmazonS3Exception("invalid part order", ErrorType.Sender, "InvalidPartOrder", "r", HttpStatusCode.BadRequest);
        }

        using var all = new MemoryStream();
        foreach (var number in numbers)
        {
            all.Write(parts[number]);
        }

        Objects[request.Key] = all.ToArray();
        Completed.Enqueue(request.Key);
        return Task.FromResult(new CompleteMultipartUploadResponse { Key = request.Key });
    }

    public override Task<AbortMultipartUploadResponse> AbortMultipartUploadAsync(
        AbortMultipartUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        _uploads.TryRemove(request.UploadId, out _);
        Aborted.Enqueue(request.UploadId);
        return Task.FromResult(new AbortMultipartUploadResponse());
    }

    public override Task<ListMultipartUploadsResponse> ListMultipartUploadsAsync(
        ListMultipartUploadsRequest request,
        CancellationToken cancellationToken = default)
    {
        ListUploadCalls++;
        return Task.FromResult(new ListMultipartUploadsResponse
        {
            MultipartUploads = [.. Leftovers],
            IsTruncated = false,
        });
    }

    public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
        GetObjectMetadataRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!Objects.TryGetValue(request.Key, out var data))
        {
            throw new AmazonS3Exception("Not Found", ErrorType.Sender, "NotFound", "r", HttpStatusCode.NotFound);
        }

        var response = new GetObjectMetadataResponse { ContentLength = data.Length, LastModified = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) };
        var until = Puts.LastOrDefault(p => p.Key == request.Key)?.ObjectLockRetainUntilDate
                    ?? Initiated.LastOrDefault(p => p.Key == request.Key)?.ObjectLockRetainUntilDate;
        if (until is not null && !IgnoresObjectLock)
        {
            response.ObjectLockRetainUntilDate = until;
        }

        return Task.FromResult(response);
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Checks the Content-MD5 integrity header like the service does.")]
    private static void Verify(byte[] data, string? sha256, string? md5)
    {
        if (sha256 is not null && sha256 != Convert.ToBase64String(SHA256.HashData(data)))
        {
            throw new AmazonS3Exception("checksum", ErrorType.Sender, "BadDigest", "r", HttpStatusCode.BadRequest);
        }

        if (md5 is not null && md5 != Convert.ToBase64String(MD5.HashData(data)))
        {
            throw new AmazonS3Exception("md5", ErrorType.Sender, "BadDigest", "r", HttpStatusCode.BadRequest);
        }
    }
}
