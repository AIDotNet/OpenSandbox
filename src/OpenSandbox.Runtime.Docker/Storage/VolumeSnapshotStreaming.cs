using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Threading.Channels;
using OpenSandbox.Abstractions;
using ZstdSharp;

namespace OpenSandbox.Runtime.Docker.Storage;

/// <summary>
/// Non-seekable read-only stream wrapper that serves already-peeked prefix bytes before delegating
/// to the underlying stream. Used for zero-copy magic-byte detection on HTTP response streams.
/// </summary>
internal sealed class PrefixedReadStream : Stream
{
    private readonly byte[] _prefix;
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private int _prefixOffset;
    private bool _disposed;

    public PrefixedReadStream(byte[] prefix, Stream inner, bool leaveOpen = false)
    {
        _prefix = prefix;
        _inner = inner;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        var remaining = _prefix.Length - _prefixOffset;
        if (remaining > 0)
        {
            var copy = Math.Min(remaining, buffer.Length);
            _prefix.AsSpan(_prefixOffset, copy).CopyTo(buffer);
            _prefixOffset += copy;
            return copy;
        }

        return _inner.Read(buffer);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return ValueTask.FromResult(0);
        }

        var remaining = _prefix.Length - _prefixOffset;
        if (remaining > 0)
        {
            var copy = Math.Min(remaining, buffer.Length);
            _prefix.AsSpan(_prefixOffset, copy).CopyTo(buffer.Span);
            _prefixOffset += copy;
            return ValueTask.FromResult(copy);
        }

        return _inner.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && !_leaveOpen)
            {
                _inner.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (!_leaveOpen)
            {
                await _inner.DisposeAsync();
            }
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Streaming SHA-256 pass-through reader that hashes every byte read in a single pass.
/// </summary>
internal sealed class HashingReadStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private string? _finalHashHex;
    private bool _disposed;

    public HashingReadStream(Stream inner, bool leaveOpen = false)
    {
        _inner = inner;
        _leaveOpen = leaveOpen;
    }

    public long BytesRead { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public string CompleteHashHex()
    {
        _finalHashHex ??= Convert.ToHexString(_hash.GetCurrentHash()).ToLowerInvariant();
        return _finalHashHex;
    }

    public async Task DrainToEndAsync(CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (await ReadAsync(buffer.AsMemory(), cancellationToken) > 0)
            {
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
        => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = _inner.Read(buffer);
        if (read > 0)
        {
            _hash.AppendData(buffer[..read]);
            BytesRead += read;
        }

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await _inner.ReadAsync(buffer, cancellationToken);
        if (read > 0)
        {
            _hash.AppendData(buffer.Span[..read]);
            BytesRead += read;
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _hash.Dispose();
                if (!_leaveOpen)
                {
                    _inner.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _hash.Dispose();
            if (!_leaveOpen)
            {
                await _inner.DisposeAsync();
            }
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Streaming SHA-256 pass-through writer that hashes and counts every plaintext archive byte written.
/// </summary>
internal sealed class HashingWriteStream : Stream
{
    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private string? _finalHashHex;
    private bool _disposed;

    public HashingWriteStream(Stream inner, bool leaveOpen = false)
    {
        _inner = inner;
        _leaveOpen = leaveOpen;
    }

    public long BytesWritten { get; private set; }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public string CompleteHashHex()
    {
        _finalHashHex ??= Convert.ToHexString(_hash.GetCurrentHash()).ToLowerInvariant();
        return _finalHashHex;
    }

    public override void Write(byte[] buffer, int offset, int count)
        => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        _hash.AppendData(buffer);
        BytesWritten += buffer.Length;
        _inner.Write(buffer);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        _hash.AppendData(buffer.Span);
        BytesWritten += buffer.Length;
        await _inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => _inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _hash.Dispose();
                if (!_leaveOpen)
                {
                    _inner.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _hash.Dispose();
            if (!_leaveOpen)
            {
                await _inner.DisposeAsync();
            }
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Multi-threaded Zstandard stream writer. Splits incoming data into fixed-size blocks, compresses
/// each block concurrently into a standard RFC 8878 Zstd frame on the thread pool, and writes the
/// frames in strict order to the downstream stream with bounded memory.
/// </summary>
internal sealed class ParallelZstdWriteStream : Stream
{
    private const int DefaultBlockSizeBytes = 2 * 1024 * 1024;

    private readonly Stream _inner;
    private readonly int _compressionLevel;
    private readonly int _blockSize;
    private readonly bool _leaveOpen;
    private readonly Channel<Task<(byte[] Buffer, int Length)>> _channel;
    private readonly CancellationTokenSource _pipelineCts;
    private readonly Task _writerTask;

    private byte[] _currentBlock;
    private int _currentLength;
    private bool _emittedAnyFrame;
    private bool _completed;
    private bool _disposed;

    public ParallelZstdWriteStream(
        Stream inner,
        int compressionLevel = 3,
        int blockSize = DefaultBlockSizeBytes,
        int maxParallelism = 0,
        bool leaveOpen = true,
        CancellationToken cancellationToken = default)
    {
        _inner = inner;
        _compressionLevel = Math.Clamp(compressionLevel, 1, 19);
        _blockSize = Math.Max(64 * 1024, blockSize);
        _leaveOpen = leaveOpen;

        var workers = maxParallelism > 0
            ? Math.Clamp(maxParallelism, 1, 16)
            : Math.Clamp(Environment.ProcessorCount, 1, 8);

        _pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _channel = Channel.CreateBounded<Task<(byte[] Buffer, int Length)>>(new BoundedChannelOptions(workers)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        _currentBlock = ArrayPool<byte>.Shared.Rent(_blockSize);
        _writerTask = Task.Run(() => DrainCompressedFramesAsync(_pipelineCts.Token), CancellationToken.None);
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
            var space = _blockSize - _currentLength;
            var toCopy = Math.Min(space, remaining.Length);
            remaining[..toCopy].Span.CopyTo(_currentBlock.AsSpan(_currentLength, toCopy));
            _currentLength += toCopy;
            remaining = remaining[toCopy..];

            if (_currentLength == _blockSize)
            {
                await DispatchCurrentBlockAsync(cancellationToken);
            }
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        try
        {
            if (_currentLength > 0 || !_emittedAnyFrame)
            {
                await DispatchCurrentBlockAsync(cancellationToken, allocateReplacement: false);
            }
            else
            {
                ArrayPool<byte>.Shared.Return(_currentBlock);
                _currentBlock = [];
            }

            _channel.Writer.TryComplete();
            await _writerTask;
        }
        catch
        {
            await _pipelineCts.CancelAsync();
            _channel.Writer.TryComplete();
            try
            {
                await _writerTask;
            }
            catch
            {
            }

            throw;
        }
    }

    private async Task DispatchCurrentBlockAsync(CancellationToken cancellationToken, bool allocateReplacement = true)
    {
        var block = _currentBlock;
        var length = _currentLength;
        _currentLength = 0;
        _emittedAnyFrame = true;
        _currentBlock = allocateReplacement ? ArrayPool<byte>.Shared.Rent(_blockSize) : [];

        var level = _compressionLevel;
        var compressTask = Task.Run(() =>
        {
            try
            {
                using var compressor = new Compressor(level);
                var bound = Compressor.GetCompressBound(length);
                var output = ArrayPool<byte>.Shared.Rent(Math.Max(64, bound));
                try
                {
                    var written = compressor.Wrap(block.AsSpan(0, length), output.AsSpan());
                    return (output, written);
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(output);
                    throw;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(block);
            }
        });

        try
        {
            await _channel.Writer.WriteAsync(compressTask, cancellationToken);
        }
        catch
        {
            // Ensure rented output buffer is returned if channel write was cancelled/failed.
            _ = compressTask.ContinueWith(
                static t =>
                {
                    if (t.IsCompletedSuccessfully)
                    {
                        ArrayPool<byte>.Shared.Return(t.Result.output);
                    }
                },
                TaskScheduler.Default);
            throw;
        }
    }

    private async Task DrainCompressedFramesAsync(CancellationToken cancellationToken)
    {
        await foreach (var task in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            var (compressed, length) = await task;
            try
            {
                if (length > 0)
                {
                    await _inner.WriteAsync(compressed.AsMemory(0, length), cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(compressed);
            }
        }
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
        if (!_completed)
        {
            await _pipelineCts.CancelAsync();
            _channel.Writer.TryComplete();
            if (_currentBlock.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_currentBlock);
                _currentBlock = [];
            }

            try
            {
                await _writerTask;
            }
            catch
            {
            }
        }

        _pipelineCts.Dispose();
        if (!_leaveOpen)
        {
            await _inner.DisposeAsync();
        }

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

/// <summary>
/// Single-pass streaming AES-256-GCM chunked encryptor producing the exact <c>OSB2</c> wire format
/// without writing any temporary plaintext or ciphertext files to disk.
/// </summary>
internal sealed class AesGcmV2EncryptStream : Stream
{
    private static readonly byte[] Magic = "OSB2"u8.ToArray();
    private const int BaseNonceSize = 8;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly Stream _inner;
    private readonly int _chunkSize;
    private readonly bool _leaveOpen;
    private readonly AesGcm _aes;
    private readonly byte[] _baseNonce;
    private readonly byte[] _nonce = new byte[NonceSize];
    private readonly byte[] _chunkAad;
    private readonly int _aadPrefixLen;
    private readonly byte[] _lenPrefix = new byte[4];
    private readonly byte[] _tag = new byte[TagSize];
    private readonly byte[] _plainBuf;
    private readonly byte[] _cipherBuf;

    private int _buffered;
    private uint _chunkIndex;
    private bool _headerWritten;
    private bool _completed;
    private bool _disposed;

    public AesGcmV2EncryptStream(
        Stream inner,
        byte[] key,
        byte[] aad,
        int chunkSize,
        bool leaveOpen = true)
    {
        _inner = inner;
        _chunkSize = chunkSize;
        _leaveOpen = leaveOpen;
        _aes = new AesGcm(key, TagSize);
        _baseNonce = RandomNumberGenerator.GetBytes(BaseNonceSize);
        Buffer.BlockCopy(_baseNonce, 0, _nonce, 0, BaseNonceSize);

        _aadPrefixLen = aad.Length;
        _chunkAad = new byte[aad.Length + 5];
        Buffer.BlockCopy(aad, 0, _chunkAad, 0, aad.Length);

        _plainBuf = ArrayPool<byte>.Shared.Rent(chunkSize);
        _cipherBuf = ArrayPool<byte>.Shared.Rent(chunkSize);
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
            // Hold back a full chunk until at least one more byte arrives so isFinal is known accurately.
            if (_buffered == _chunkSize)
            {
                await EmitChunkAsync(isFinal: false, cancellationToken);
            }

            var space = _chunkSize - _buffered;
            var toCopy = Math.Min(space, remaining.Length);
            remaining[..toCopy].Span.CopyTo(_plainBuf.AsSpan(_buffered, toCopy));
            _buffered += toCopy;
            remaining = remaining[toCopy..];
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public async Task CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        await EmitChunkAsync(isFinal: true, cancellationToken);
    }

    private async Task EmitChunkAsync(bool isFinal, CancellationToken cancellationToken)
    {
        if (!_headerWritten)
        {
            var header = new byte[Magic.Length + BaseNonceSize + 4];
            Buffer.BlockCopy(Magic, 0, header, 0, Magic.Length);
            Buffer.BlockCopy(_baseNonce, 0, header, Magic.Length, BaseNonceSize);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(Magic.Length + BaseNonceSize, 4), _chunkSize);
            await _inner.WriteAsync(header, cancellationToken);
            _headerWritten = true;
        }

        var len = _buffered;
        _buffered = 0;

        BinaryPrimitives.WriteUInt32BigEndian(_nonce.AsSpan(BaseNonceSize, 4), _chunkIndex);
        BinaryPrimitives.WriteUInt32BigEndian(_chunkAad.AsSpan(_aadPrefixLen, 4), _chunkIndex);
        _chunkAad[_aadPrefixLen + 4] = isFinal ? (byte)1 : (byte)0;

        _aes.Encrypt(_nonce, _plainBuf.AsSpan(0, len), _cipherBuf.AsSpan(0, len), _tag, _chunkAad);

        BinaryPrimitives.WriteInt32BigEndian(_lenPrefix, len);
        await _inner.WriteAsync(_lenPrefix, cancellationToken);
        await _inner.WriteAsync(_tag, cancellationToken);
        if (len > 0)
        {
            await _inner.WriteAsync(_cipherBuf.AsMemory(0, len), cancellationToken);
        }

        _chunkIndex++;
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _aes.Dispose();
                ArrayPool<byte>.Shared.Return(_plainBuf, clearArray: true);
                ArrayPool<byte>.Shared.Return(_cipherBuf);
                if (!_leaveOpen)
                {
                    _inner.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _aes.Dispose();
            ArrayPool<byte>.Shared.Return(_plainBuf, clearArray: true);
            ArrayPool<byte>.Shared.Return(_cipherBuf);
            if (!_leaveOpen)
            {
                await _inner.DisposeAsync();
            }
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Single-pass streaming AES-256-GCM chunked decryptor for <c>OSB2</c> streams.
/// Works on non-seekable streams (such as S3 HTTP responses) by peeking the next 4-byte length prefix
/// to authenticate <c>isFinal</c> and detect truncation identically to file-based decryption.
/// </summary>
internal sealed class AesGcmV2DecryptStream : Stream
{
    private static readonly byte[] Magic = "OSB2"u8.ToArray();
    private const int BaseNonceSize = 8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int MaxChunkSize = 64 * 1024 * 1024;

    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private readonly AesGcm _aes;
    private readonly byte[] _nonce = new byte[NonceSize];
    private readonly byte[] _chunkAad;
    private readonly int _aadPrefixLen;
    private readonly byte[] _tag = new byte[TagSize];
    private readonly byte[] _pendingLenPrefix = new byte[4];
    private readonly byte[] _nextLenPrefix = new byte[4];

    private int _chunkSize;
    private byte[] _cipherBuf = [];
    private byte[] _plainBuf = [];
    private int _plainOffset;
    private int _plainLength;
    private uint _chunkIndex;
    private bool _initialized;
    private bool _eof;
    private bool _disposed;

    public AesGcmV2DecryptStream(Stream inner, byte[] key, byte[] aad, bool leaveOpen = false)
    {
        _inner = inner;
        _leaveOpen = leaveOpen;
        _aes = new AesGcm(key, TagSize);
        _aadPrefixLen = aad.Length;
        _chunkAad = new byte[aad.Length + 5];
        Buffer.BlockCopy(aad, 0, _chunkAad, 0, aad.Length);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (!_initialized)
        {
            await InitializeAsync(cancellationToken);
        }

        while (true)
        {
            var available = _plainLength - _plainOffset;
            if (available > 0)
            {
                var toCopy = Math.Min(available, buffer.Length);
                _plainBuf.AsSpan(_plainOffset, toCopy).CopyTo(buffer.Span);
                _plainOffset += toCopy;
                return toCopy;
            }

            if (_eof)
            {
                return 0;
            }

            await ReadAndDecryptNextChunkAsync(cancellationToken);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var headerLen = Magic.Length + BaseNonceSize + 4;
        var header = new byte[headerLen];
        var read = await ReadAtMostAsync(_inner, header, cancellationToken);
        if (read < headerLen
            || header[0] != Magic[0]
            || header[1] != Magic[1]
            || header[2] != Magic[2]
            || header[3] != Magic[3])
        {
            throw new SandboxConflictException("Encrypted volume snapshot header is invalid.", "SnapshotCorrupted");
        }

        var chunkSize = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(Magic.Length + BaseNonceSize, 4));
        if (chunkSize <= 0 || chunkSize > MaxChunkSize)
        {
            throw new SandboxConflictException($"Encrypted volume snapshot chunk size {chunkSize} is invalid.", "SnapshotCorrupted");
        }

        Buffer.BlockCopy(header, Magic.Length, _nonce, 0, BaseNonceSize);
        _chunkSize = chunkSize;
        _cipherBuf = ArrayPool<byte>.Shared.Rent(chunkSize);
        _plainBuf = ArrayPool<byte>.Shared.Rent(chunkSize);

        var firstLenRead = await ReadAtMostAsync(_inner, _pendingLenPrefix, cancellationToken);
        if (firstLenRead == 0)
        {
            throw new SandboxConflictException("Encrypted volume snapshot contains no data chunks.", "SnapshotCorrupted");
        }

        if (firstLenRead < 4)
        {
            throw new SandboxConflictException("Encrypted volume snapshot chunk header is truncated.", "SnapshotCorrupted");
        }

        _initialized = true;
    }

    private async Task ReadAndDecryptNextChunkAsync(CancellationToken cancellationToken)
    {
        var plainLen = BinaryPrimitives.ReadInt32BigEndian(_pendingLenPrefix);
        if (plainLen < 0 || plainLen > _chunkSize)
        {
            throw new SandboxConflictException("Encrypted volume snapshot chunk length is invalid.", "SnapshotCorrupted");
        }

        if (await ReadAtMostAsync(_inner, _tag, cancellationToken) < TagSize)
        {
            throw new SandboxConflictException("Encrypted volume snapshot chunk header is truncated.", "SnapshotCorrupted");
        }

        if (plainLen > 0 && await ReadAtMostAsync(_inner, _cipherBuf.AsMemory(0, plainLen), cancellationToken) < plainLen)
        {
            throw new SandboxConflictException("Encrypted volume snapshot chunk length is invalid.", "SnapshotCorrupted");
        }

        // Peek the next chunk's 4-byte length prefix to determine whether this chunk is final.
        var nextRead = await ReadAtMostAsync(_inner, _nextLenPrefix, cancellationToken);
        bool isFinal;
        if (nextRead == 0)
        {
            isFinal = true;
            _eof = true;
        }
        else if (nextRead < 4)
        {
            throw new SandboxConflictException("Encrypted volume snapshot chunk header is truncated.", "SnapshotCorrupted");
        }
        else
        {
            isFinal = false;
            Buffer.BlockCopy(_nextLenPrefix, 0, _pendingLenPrefix, 0, 4);
        }

        BinaryPrimitives.WriteUInt32BigEndian(_nonce.AsSpan(BaseNonceSize, 4), _chunkIndex);
        BinaryPrimitives.WriteUInt32BigEndian(_chunkAad.AsSpan(_aadPrefixLen, 4), _chunkIndex);
        _chunkAad[_aadPrefixLen + 4] = isFinal ? (byte)1 : (byte)0;

        try
        {
            _aes.Decrypt(_nonce, _cipherBuf.AsSpan(0, plainLen), _tag, _plainBuf.AsSpan(0, plainLen), _chunkAad);
        }
        catch (CryptographicException ex)
        {
            throw new SandboxConflictException($"Failed to decrypt volume snapshot: {ex.Message}", "SnapshotDecryptionFailed");
        }

        _plainOffset = 0;
        _plainLength = plainLen;
        _chunkIndex++;
    }

    internal static async Task<int> ReadAtMostAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[total..], cancellationToken);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _aes.Dispose();
                if (_plainBuf.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(_plainBuf, clearArray: true);
                    _plainBuf = [];
                }

                if (_cipherBuf.Length > 0)
                {
                    ArrayPool<byte>.Shared.Return(_cipherBuf);
                    _cipherBuf = [];
                }

                if (!_leaveOpen)
                {
                    _inner.Dispose();
                }
            }
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _aes.Dispose();
            if (_plainBuf.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_plainBuf, clearArray: true);
                _plainBuf = [];
            }

            if (_cipherBuf.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_cipherBuf);
                _cipherBuf = [];
            }

            if (!_leaveOpen)
            {
                await _inner.DisposeAsync();
            }
        }

        GC.SuppressFinalize(this);
    }
}
