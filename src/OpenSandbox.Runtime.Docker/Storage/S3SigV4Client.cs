using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using OpenSandbox.Abstractions;
using OpenSandbox.Abstractions.Services;

namespace OpenSandbox.Runtime.Docker.Storage;

/// <summary>
/// Minimal zero-dependency S3-compatible HTTP client implementing AWS Signature Version 4 (SigV4).
/// Compatible with AWS S3, Aliyun OSS (S3 endpoint), Cloudflare R2, MinIO, and RustFS.
/// </summary>
public sealed class S3SigV4Client : IDisposable
{
    private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    private const long MultipartUploadThresholdBytes = 32 * 1024 * 1024;
    private const int DefaultMultipartPartSizeBytes = 16 * 1024 * 1024;
    private const int MaxMultipartParts = 10_000;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public S3SigV4Client(TimeSpan? timeout = null)
    {
        _httpClient = new HttpClient
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(5)
        };
        _ownsClient = true;
    }

    internal S3SigV4Client(HttpClient httpClient, bool ownsClient = false)
    {
        _httpClient = httpClient;
        _ownsClient = ownsClient;
    }

    public async Task PutObjectFromFileAsync(
        VolumeS3Target target,
        string objectKey,
        string filePath,
        string contentType,
        CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(filePath);
        if (!fileInfo.Exists)
        {
            throw new SandboxNotFoundException($"Upload source file '{filePath}' does not exist.");
        }

        if (fileInfo.Length > MultipartUploadThresholdBytes)
        {
            await PutObjectMultipartFromFileAsync(target, objectKey, filePath, fileInfo.Length, contentType, cancellationToken);
            return;
        }

        string payloadHash;
        await using (var hashStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true))
        {
            payloadHash = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, cancellationToken)).ToLowerInvariant();
        }

        var uri = BuildObjectUri(target, objectKey);
        await using var uploadStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
        using var streamContent = new StreamContent(uploadStream, 256 * 1024);
        streamContent.Headers.ContentLength = fileInfo.Length;
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            streamContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        using var request = CreateSignedRequest(
            HttpMethod.Put,
            uri,
            target,
            payloadHash,
            streamContent,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 PUT '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }
    }

    internal async Task PutObjectMultipartFromFileAsync(
        VolumeS3Target target,
        string objectKey,
        string filePath,
        long fileLength,
        string contentType,
        CancellationToken cancellationToken,
        int? partSizeOverride = null)
    {
        var baseUri = BuildObjectUri(target, objectKey);
        var partSize = partSizeOverride is > 0
            ? partSizeOverride.Value
            : (int)Math.Max(DefaultMultipartPartSizeBytes, (fileLength + MaxMultipartParts - 1) / MaxMultipartParts);

        // 1. Initiate multipart upload
        var initUri = AppendQuery(baseUri, "uploads=");
        string uploadId;
        using (var initReq = CreateSignedRequest(HttpMethod.Post, initUri, target, EmptySha256, content: null, DateTimeOffset.UtcNow))
        using (var initResp = await _httpClient.SendAsync(initReq, cancellationToken))
        {
            var initBody = await initResp.Content.ReadAsStringAsync(cancellationToken);
            if (!initResp.IsSuccessStatusCode)
            {
                throw new SandboxException(
                    "S3UploadFailed",
                    $"S3 InitiateMultipartUpload '{objectKey}' failed with HTTP {(int)initResp.StatusCode}: {(initBody.Length <= 512 ? initBody : initBody[..512])}",
                    502);
            }

            uploadId = ParseUploadId(initBody);
        }

        var parts = new List<(int PartNumber, string ETag)>();
        try
        {
            // 2. Upload parts sequentially in constant memory (partSize buffer)
            var buffer = new byte[partSize];
            await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
            var remaining = fileLength;
            var partNumber = 1;

            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min(partSize, remaining);
                await fileStream.ReadExactlyAsync(buffer.AsMemory(0, toRead), cancellationToken);
                remaining -= toRead;

                var payloadHash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, toRead))).ToLowerInvariant();
                var partUri = AppendQuery(baseUri, $"partNumber={partNumber}&uploadId={UriEncodeSegment(uploadId)}");

                using var partContent = new ByteArrayContent(buffer, 0, toRead);
                if (!string.IsNullOrWhiteSpace(contentType))
                {
                    partContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
                }

                using var partReq = CreateSignedRequest(HttpMethod.Put, partUri, target, payloadHash, partContent, DateTimeOffset.UtcNow);
                using var partResp = await _httpClient.SendAsync(partReq, cancellationToken);
                if (!partResp.IsSuccessStatusCode)
                {
                    var errBody = await ReadErrorBodyAsync(partResp, cancellationToken);
                    throw new SandboxException(
                        "S3UploadFailed",
                        $"S3 UploadPart {partNumber} for '{objectKey}' failed with HTTP {(int)partResp.StatusCode}: {errBody}",
                        502);
                }

                var etag = partResp.Headers.ETag?.Tag;
                if (string.IsNullOrWhiteSpace(etag)
                    && partResp.Headers.TryGetValues("ETag", out var etagValues))
                {
                    etag = etagValues.FirstOrDefault();
                }

                if (string.IsNullOrWhiteSpace(etag))
                {
                    throw new SandboxException(
                        "S3UploadFailed",
                        $"S3 UploadPart {partNumber} for '{objectKey}' did not return an ETag header.",
                        502);
                }

                parts.Add((partNumber, etag.Trim()));
                partNumber++;
            }

            // 3. Complete multipart upload
            var completeXml = BuildCompleteMultipartXml(parts);
            var completeBytes = Encoding.UTF8.GetBytes(completeXml);
            var completeUri = AppendQuery(baseUri, $"uploadId={UriEncodeSegment(uploadId)}");
            using var completeReq = CreateSignedRequest(HttpMethod.Post, completeUri, target, completeBytes, "application/xml", DateTimeOffset.UtcNow);
            using var completeResp = await _httpClient.SendAsync(completeReq, cancellationToken);
            if (!completeResp.IsSuccessStatusCode)
            {
                var errBody = await ReadErrorBodyAsync(completeResp, cancellationToken);
                throw new SandboxException(
                    "S3UploadFailed",
                    $"S3 CompleteMultipartUpload '{objectKey}' failed with HTTP {(int)completeResp.StatusCode}: {errBody}",
                    502);
            }
        }
        catch
        {
            try
            {
                var abortUri = AppendQuery(baseUri, $"uploadId={UriEncodeSegment(uploadId)}");
                using var abortReq = CreateSignedRequest(HttpMethod.Delete, abortUri, target, EmptySha256, content: null, DateTimeOffset.UtcNow);
                using var _ = await _httpClient.SendAsync(abortReq, CancellationToken.None);
            }
            catch
            {
            }

            throw;
        }
    }

    private static Uri AppendQuery(Uri baseUri, string query)
    {
        var builder = new UriBuilder(baseUri) { Query = query };
        return builder.Uri;
    }

    private static string ParseUploadId(string xml)
    {
        var doc = XDocument.Parse(xml);
        var uploadId = doc.Descendants().FirstOrDefault(static e => e.Name.LocalName == "UploadId")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(uploadId))
        {
            throw new SandboxException("S3UploadFailed", "S3 InitiateMultipartUpload response did not include an UploadId.", 502);
        }

        return uploadId;
    }

    private static string BuildCompleteMultipartXml(IReadOnlyList<(int PartNumber, string ETag)> parts)
    {
        var doc = new XElement(
            "CompleteMultipartUpload",
            parts.Select(static p => new XElement(
                "Part",
                new XElement("PartNumber", p.PartNumber),
                new XElement("ETag", p.ETag))));
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    public async Task PutObjectFromStreamAsync(
        VolumeS3Target target,
        string objectKey,
        string contentType,
        Func<Stream, CancellationToken, Task> writeBodyAsync,
        CancellationToken cancellationToken,
        int? partSizeOverride = null,
        int maxConcurrentParts = 4)
    {
        ArgumentNullException.ThrowIfNull(writeBodyAsync);
        var partSize = partSizeOverride is > 0 ? partSizeOverride.Value : DefaultMultipartPartSizeBytes;
        var concurrency = Math.Clamp(maxConcurrentParts, 1, 16);

        await using var sink = new S3StreamingUploadSinkStream(this, target, objectKey, contentType, partSize, concurrency);
        try
        {
            await writeBodyAsync(sink, cancellationToken);
            await sink.CompleteAsync(cancellationToken);
        }
        catch
        {
            await sink.AbortBestEffortAsync();
            throw;
        }
    }

    public async Task<S3ObjectDownload?> OpenObjectStreamAsync(
        VolumeS3Target target,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Get,
            uri,
            target,
            payloadHash: EmptySha256,
            content: null,
            DateTimeOffset.UtcNow);

        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            try
            {
                var body = await ReadErrorBodyAsync(response, cancellationToken);
                throw new SandboxException(
                    "S3DownloadFailed",
                    $"S3 GET '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                    502);
            }
            finally
            {
                response.Dispose();
            }
        }

        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new S3ObjectDownload(response, stream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task PutSingleObjectBufferAsync(
        VolumeS3Target target,
        string objectKey,
        byte[] buffer,
        int count,
        string contentType,
        CancellationToken cancellationToken)
    {
        var payloadHash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, count))).ToLowerInvariant();
        var uri = BuildObjectUri(target, objectKey);
        using var bodyContent = new ByteArrayContent(buffer, 0, count);
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            bodyContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        using var request = CreateSignedRequest(HttpMethod.Put, uri, target, payloadHash, bodyContent, DateTimeOffset.UtcNow);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 PUT '{objectKey}' failed with HTTP {(int)response.StatusCode}: {errBody}",
                502);
        }
    }

    private async Task<string> InitiateMultipartUploadAsync(
        VolumeS3Target target,
        Uri baseUri,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var initUri = AppendQuery(baseUri, "uploads=");
        using var initReq = CreateSignedRequest(HttpMethod.Post, initUri, target, EmptySha256, content: null, DateTimeOffset.UtcNow);
        using var initResp = await _httpClient.SendAsync(initReq, cancellationToken);
        var initBody = await initResp.Content.ReadAsStringAsync(cancellationToken);
        if (!initResp.IsSuccessStatusCode)
        {
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 InitiateMultipartUpload '{objectKey}' failed with HTTP {(int)initResp.StatusCode}: {(initBody.Length <= 512 ? initBody : initBody[..512])}",
                502);
        }

        return ParseUploadId(initBody);
    }

    private async Task<string> UploadPartAsync(
        VolumeS3Target target,
        Uri baseUri,
        string objectKey,
        string uploadId,
        int partNumber,
        byte[] buffer,
        int count,
        string contentType,
        CancellationToken cancellationToken)
    {
        var payloadHash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, count))).ToLowerInvariant();
        var partUri = AppendQuery(baseUri, $"partNumber={partNumber}&uploadId={UriEncodeSegment(uploadId)}");

        using var partContent = new ByteArrayContent(buffer, 0, count);
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            partContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }

        using var partReq = CreateSignedRequest(HttpMethod.Put, partUri, target, payloadHash, partContent, DateTimeOffset.UtcNow);
        using var partResp = await _httpClient.SendAsync(partReq, cancellationToken);
        if (!partResp.IsSuccessStatusCode)
        {
            var errBody = await ReadErrorBodyAsync(partResp, cancellationToken);
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 UploadPart {partNumber} for '{objectKey}' failed with HTTP {(int)partResp.StatusCode}: {errBody}",
                502);
        }

        var etag = partResp.Headers.ETag?.Tag;
        if (string.IsNullOrWhiteSpace(etag)
            && partResp.Headers.TryGetValues("ETag", out var etagValues))
        {
            etag = etagValues.FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(etag))
        {
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 UploadPart {partNumber} for '{objectKey}' did not return an ETag header.",
                502);
        }

        return etag.Trim();
    }

    private async Task CompleteMultipartUploadAsync(
        VolumeS3Target target,
        Uri baseUri,
        string objectKey,
        string uploadId,
        IReadOnlyList<(int PartNumber, string ETag)> parts,
        CancellationToken cancellationToken)
    {
        var completeXml = BuildCompleteMultipartXml(parts);
        var completeBytes = Encoding.UTF8.GetBytes(completeXml);
        var completeUri = AppendQuery(baseUri, $"uploadId={UriEncodeSegment(uploadId)}");
        using var completeReq = CreateSignedRequest(HttpMethod.Post, completeUri, target, completeBytes, "application/xml", DateTimeOffset.UtcNow);
        using var completeResp = await _httpClient.SendAsync(completeReq, cancellationToken);
        if (!completeResp.IsSuccessStatusCode)
        {
            var errBody = await ReadErrorBodyAsync(completeResp, cancellationToken);
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 CompleteMultipartUpload '{objectKey}' failed with HTTP {(int)completeResp.StatusCode}: {errBody}",
                502);
        }
    }

    private async Task AbortMultipartUploadBestEffortAsync(VolumeS3Target target, Uri baseUri, string uploadId)
    {
        try
        {
            var abortUri = AppendQuery(baseUri, $"uploadId={UriEncodeSegment(uploadId)}");
            using var abortReq = CreateSignedRequest(HttpMethod.Delete, abortUri, target, EmptySha256, content: null, DateTimeOffset.UtcNow);
            using var _ = await _httpClient.SendAsync(abortReq, CancellationToken.None);
        }
        catch
        {
        }
    }

    public sealed class S3ObjectDownload : IAsyncDisposable, IDisposable
    {
        private readonly HttpResponseMessage _response;

        internal S3ObjectDownload(HttpResponseMessage response, Stream contentStream)
        {
            _response = response;
            ContentStream = contentStream;
        }

        public Stream ContentStream { get; }

        public long? ContentLength => _response.Content.Headers.ContentLength;

        public void Dispose()
        {
            ContentStream.Dispose();
            _response.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await ContentStream.DisposeAsync();
            _response.Dispose();
        }
    }

    private sealed class S3StreamingUploadSinkStream : Stream
    {
        private readonly S3SigV4Client _client;
        private readonly VolumeS3Target _target;
        private readonly string _objectKey;
        private readonly Uri _baseUri;
        private readonly string _contentType;
        private readonly int _partSize;
        private readonly SemaphoreSlim _concurrencyGate;
        private readonly List<Task> _inFlightTasks = [];
        private readonly ConcurrentBag<(int PartNumber, string ETag)> _uploadedParts = [];

        private byte[] _buffer;
        private int _buffered;
        private string? _uploadId;
        private int _nextPartNumber = 1;
        private bool _completed;
        private bool _aborted;
        private bool _disposed;

        public S3StreamingUploadSinkStream(
            S3SigV4Client client,
            VolumeS3Target target,
            string objectKey,
            string contentType,
            int partSize,
            int maxConcurrentParts)
        {
            _client = client;
            _target = target;
            _objectKey = objectKey;
            _baseUri = BuildObjectUri(target, objectKey);
            _contentType = contentType;
            _partSize = partSize;
            _concurrencyGate = new SemaphoreSlim(maxConcurrentParts, maxConcurrentParts);
            _buffer = ArrayPool<byte>.Shared.Rent(partSize);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
            => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_completed, this);

            var remaining = buffer;
            while (!remaining.IsEmpty)
            {
                // Flush the full buffer as a multipart part only once more bytes arrive,
                // so objects <= partSize stay a single PUT without multipart overhead.
                if (_buffered == _partSize)
                {
                    await FlushBufferAsPartAsync(cancellationToken, allocateReplacement: true);
                }

                var space = _partSize - _buffered;
                var toCopy = Math.Min(space, remaining.Length);
                remaining[..toCopy].Span.CopyTo(_buffer.AsSpan(_buffered, toCopy));
                _buffered += toCopy;
                remaining = remaining[toCopy..];
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;

            if (_uploadId == null)
            {
                var buf = _buffer;
                var count = _buffered;
                _buffer = [];
                _buffered = 0;
                try
                {
                    await _client.PutSingleObjectBufferAsync(_target, _objectKey, buf, count, _contentType, cancellationToken);
                }
                finally
                {
                    if (buf.Length > 0)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }
                }

                return;
            }

            if (_buffered > 0)
            {
                await FlushBufferAsPartAsync(cancellationToken, allocateReplacement: false);
            }
            else if (_buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = [];
            }

            await Task.WhenAll(_inFlightTasks);

            var orderedParts = _uploadedParts.OrderBy(static p => p.PartNumber).ToList();
            await _client.CompleteMultipartUploadAsync(_target, _baseUri, _objectKey, _uploadId, orderedParts, cancellationToken);
        }

        public async Task AbortBestEffortAsync()
        {
            if (_aborted)
            {
                return;
            }

            _aborted = true;

            if (_inFlightTasks.Count > 0)
            {
                try
                {
                    await Task.WhenAll(_inFlightTasks);
                }
                catch
                {
                }
            }

            if (_uploadId != null)
            {
                await _client.AbortMultipartUploadBestEffortAsync(_target, _baseUri, _uploadId);
            }
        }

        private async Task FlushBufferAsPartAsync(CancellationToken cancellationToken, bool allocateReplacement)
        {
            if (_uploadId == null)
            {
                _uploadId = await _client.InitiateMultipartUploadAsync(_target, _baseUri, _objectKey, cancellationToken);
            }

            var partNumber = _nextPartNumber++;
            if (partNumber > MaxMultipartParts)
            {
                throw new SandboxException(
                    "S3UploadFailed",
                    $"S3 multipart upload for '{_objectKey}' exceeded maximum part count ({MaxMultipartParts}).",
                    502);
            }

            await _concurrencyGate.WaitAsync(cancellationToken);

            // Surface any already-failed upload part immediately instead of continuing to compress/upload.
            var failed = _inFlightTasks.FirstOrDefault(static t => t.IsFaulted);
            if (failed != null)
            {
                _concurrencyGate.Release();
                await failed;
            }

            var partBuf = _buffer;
            var partLen = _buffered;
            _buffered = 0;
            _buffer = allocateReplacement ? ArrayPool<byte>.Shared.Rent(_partSize) : [];

            var uploadId = _uploadId;
            var task = Task.Run(async () =>
            {
                try
                {
                    var etag = await _client.UploadPartAsync(
                        _target,
                        _baseUri,
                        _objectKey,
                        uploadId,
                        partNumber,
                        partBuf,
                        partLen,
                        _contentType,
                        cancellationToken);
                    _uploadedParts.Add((partNumber, etag));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(partBuf);
                    _concurrencyGate.Release();
                }
            }, cancellationToken);

            _inFlightTasks.Add(task);
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!_completed && !_aborted)
            {
                await AbortBestEffortAsync();
            }

            if (_buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = [];
            }

            _concurrencyGate.Dispose();
            GC.SuppressFinalize(this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            base.Dispose(disposing);
        }
    }

    public async Task<bool> GetObjectToFileAsync(
        VolumeS3Target target,
        string objectKey,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Get,
            uri,
            target,
            payloadHash: EmptySha256,
            content: null,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3DownloadFailed",
                $"S3 GET '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true);
        await responseStream.CopyToAsync(fileStream, 256 * 1024, cancellationToken);
        return true;
    }

    public async Task PutObjectAsync(
        VolumeS3Target target,
        string objectKey,
        byte[] content,
        string contentType,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Put,
            uri,
            target,
            content,
            contentType,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3UploadFailed",
                $"S3 PUT '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }
    }

    public async Task<byte[]?> GetObjectAsync(
        VolumeS3Target target,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Get,
            uri,
            target,
            payload: null,
            contentType: null,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3DownloadFailed",
                $"S3 GET '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task DeleteObjectAsync(
        VolumeS3Target target,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var uri = BuildObjectUri(target, objectKey);
        using var request = CreateSignedRequest(
            HttpMethod.Delete,
            uri,
            target,
            payload: null,
            contentType: null,
            DateTimeOffset.UtcNow);

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadErrorBodyAsync(response, cancellationToken);
            throw new SandboxException(
                "S3DeleteFailed",
                $"S3 DELETE '{objectKey}' failed with HTTP {(int)response.StatusCode}: {body}",
                502);
        }
    }

    internal static Uri BuildObjectUri(VolumeS3Target target, string objectKey)
    {
        if (string.IsNullOrWhiteSpace(target.Endpoint))
        {
            throw new SandboxValidationException("S3 endpoint is required.");
        }

        if (string.IsNullOrWhiteSpace(target.Bucket))
        {
            throw new SandboxValidationException("S3 bucket is required.");
        }

        var endpointRaw = target.Endpoint.Trim();
        if (!endpointRaw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !endpointRaw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            endpointRaw = $"https://{endpointRaw}";
        }

        if (!Uri.TryCreate(endpointRaw.TrimEnd('/'), UriKind.Absolute, out var baseUri))
        {
            throw new SandboxValidationException($"Invalid S3 endpoint URI '{target.Endpoint}'.");
        }

        var bucket = target.Bucket.Trim().Trim('/');
        var encodedKey = EncodeObjectKeyPath(objectKey);

        if (target.UsePathStyle)
        {
            var basePath = baseUri.AbsolutePath.TrimEnd('/');
            var path = $"{basePath}/{UriEncodeSegment(bucket)}/{encodedKey}";
            var builder = new UriBuilder(baseUri) { Path = path };
            return builder.Uri;
        }

        var virtualHost = $"{bucket}.{baseUri.Host}";
        var vBuilder = new UriBuilder(baseUri)
        {
            Host = virtualHost,
            Path = $"/{encodedKey}"
        };
        return vBuilder.Uri;
    }

    internal static HttpRequestMessage CreateSignedRequest(
        HttpMethod method,
        Uri uri,
        VolumeS3Target target,
        byte[]? payload,
        string? contentType,
        DateTimeOffset timestamp)
    {
        var payloadHash = payload is { Length: > 0 }
            ? Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()
            : EmptySha256;

        HttpContent? content = null;
        if (payload != null)
        {
            var byteContent = new ByteArrayContent(payload);
            if (!string.IsNullOrWhiteSpace(contentType))
            {
                byteContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }

            content = byteContent;
        }

        return CreateSignedRequest(method, uri, target, payloadHash, content, timestamp);
    }

    internal static HttpRequestMessage CreateSignedRequest(
        HttpMethod method,
        Uri uri,
        VolumeS3Target target,
        string payloadHash,
        HttpContent? content,
        DateTimeOffset timestamp)
    {
        if (string.IsNullOrWhiteSpace(target.AccessKeyId) || string.IsNullOrWhiteSpace(target.SecretAccessKey))
        {
            throw new SandboxValidationException("S3 accessKeyId and secretAccessKey are required.");
        }

        var region = string.IsNullOrWhiteSpace(target.Region) ? "us-east-1" : target.Region.Trim();
        var utc = timestamp.ToUniversalTime();
        var amzDate = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        var hostHeader = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var canonicalHeaders = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = hostHeader,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = amzDate
        };

        if (!string.IsNullOrWhiteSpace(target.SessionToken))
        {
            canonicalHeaders["x-amz-security-token"] = target.SessionToken.Trim();
        }

        var canonicalUri = CanonicalizePath(uri.AbsolutePath);
        var canonicalQuery = CanonicalizeQuery(uri.Query);
        var canonicalHeadersStr = new StringBuilder();
        var signedHeadersBuilder = new StringBuilder();
        var first = true;
        foreach (var (name, value) in canonicalHeaders)
        {
            canonicalHeadersStr.Append(name).Append(':').Append(value.Trim()).Append('\n');
            if (!first)
            {
                signedHeadersBuilder.Append(';');
            }

            signedHeadersBuilder.Append(name);
            first = false;
        }

        var signedHeaders = signedHeadersBuilder.ToString();
        var canonicalRequest = string.Join(
            '\n',
            method.Method.ToUpperInvariant(),
            canonicalUri,
            canonicalQuery,
            canonicalHeadersStr.ToString(),
            signedHeaders,
            payloadHash);

        var credentialScope = $"{dateStamp}/{region}/s3/aws4_request";
        var canonicalRequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();
        var stringToSign = string.Join(
            '\n',
            "AWS4-HMAC-SHA256",
            amzDate,
            credentialScope,
            canonicalRequestHash);

        var signingKey = DeriveSigningKey(target.SecretAccessKey, dateStamp, region, "s3");
        var signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

        var request = new HttpRequestMessage(method, uri);
        request.Headers.Host = hostHeader;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        if (!string.IsNullOrWhiteSpace(target.SessionToken))
        {
            request.Headers.TryAddWithoutValidation("x-amz-security-token", target.SessionToken.Trim());
        }

        var authHeader = $"AWS4-HMAC-SHA256 Credential={target.AccessKeyId.Trim()}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
        request.Headers.TryAddWithoutValidation("Authorization", authHeader);

        if (content != null)
        {
            request.Content = content;
        }

        return request;
    }

    private static byte[] DeriveSigningKey(string secretAccessKey, string dateStamp, string region, string service)
    {
        var kSecret = Encoding.UTF8.GetBytes("AWS4" + secretAccessKey);
        var kDate = HmacSha256(kSecret, dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private static string EncodeObjectKeyPath(string objectKey)
    {
        var trimmed = objectKey.Trim().TrimStart('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new SandboxValidationException("S3 object key must not be empty.");
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', segments.Select(UriEncodeSegment));
    }

    private static string CanonicalizePath(string absolutePath)
    {
        if (string.IsNullOrEmpty(absolutePath) || absolutePath == "/")
        {
            return "/";
        }

        var decodedSegments = absolutePath
            .Split('/', StringSplitOptions.None)
            .Select(static seg => UriEncodeSegment(Uri.UnescapeDataString(seg)));
        return string.Join('/', decodedSegments);
    }

    private static string CanonicalizeQuery(string query)
    {
        if (string.IsNullOrEmpty(query) || query == "?")
        {
            return string.Empty;
        }

        var pairs = query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(static pair =>
            {
                var idx = pair.IndexOf('=');
                if (idx < 0)
                {
                    return (Key: UriEncodeSegment(Uri.UnescapeDataString(pair)), Value: string.Empty);
                }

                var k = UriEncodeSegment(Uri.UnescapeDataString(pair[..idx]));
                var v = UriEncodeSegment(Uri.UnescapeDataString(pair[(idx + 1)..]));
                return (Key: k, Value: v);
            })
            .OrderBy(static p => p.Key, StringComparer.Ordinal)
            .ThenBy(static p => p.Value, StringComparer.Ordinal)
            .Select(static p => $"{p.Key}={p.Value}");

        return string.Join('&', pairs);
    }

    private static string UriEncodeSegment(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var b in Encoding.UTF8.GetBytes(input))
        {
            var c = (char)b;
            if ((c >= 'A' && c <= 'Z')
                || (c >= 'a' && c <= 'z')
                || (c >= '0' && c <= '9')
                || c is '_' or '-' or '~' or '.')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return body.Length <= 512 ? body : body[..512];
        }
        catch
        {
            return response.ReasonPhrase ?? string.Empty;
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
