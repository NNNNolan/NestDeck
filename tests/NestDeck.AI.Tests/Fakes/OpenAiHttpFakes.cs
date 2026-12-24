using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using NestDeck.Core.Security;

namespace NestDeck.AI.Tests;

public sealed class TestSecretProvider : ISecretProvider
{
    private readonly Func<SecretReference, CancellationToken, ValueTask<SecretMaterial?>> _resolve;
    private int _resolveCount;

    public TestSecretProvider(Func<SecretReference, CancellationToken, ValueTask<SecretMaterial?>> resolve)
    {
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
    }

    public int ResolveCount => Volatile.Read(ref _resolveCount);

    public static TestSecretProvider ForKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new TestSecretProvider(
            (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromString(key)));
    }

    public static TestSecretProvider FromBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return new TestSecretProvider(
            (_, _) => ValueTask.FromResult<SecretMaterial?>(
                SecretMaterial.FromUtf8Bytes(bytes)));
    }

    public ValueTask<SecretMaterial?> ResolveAsync(
        SecretReference reference,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _resolveCount);
        return _resolve(reference, cancellationToken);
    }
}

public sealed record CapturedHttpRequest(
    string Method,
    string RequestUri,
    byte[] Body,
    string? AuthorizationScheme,
    string? AuthorizationParameter,
    string? ContentType,
    IReadOnlyList<string> Accept,
    IReadOnlyList<string> HeaderValues);

public sealed class RecordingHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _send;
    private readonly ConcurrentQueue<CapturedHttpRequest> _requests = new();
    private int _sendCount;
    private int _disposeCount;
    private int _disposed;

    public RecordingHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        _send = send ?? throw new ArgumentNullException(nameof(send));
    }

    public int SendCount => Volatile.Read(ref _sendCount);

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public IReadOnlyList<CapturedHttpRequest> Requests => _requests.ToArray();

    public CapturedHttpRequest LastRequest => _requests.Last();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _sendCount);
        var body = request.Content is null
            ? Array.Empty<byte>()
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers = request.Headers;
        if (request.Content is not null)
        {
            headers = headers.Concat(request.Content.Headers);
        }

        var headerValues = headers
            .SelectMany(static header => header.Value.Select(value => $"{header.Key}: {value}"))
            .ToArray();
        var captured = new CapturedHttpRequest(
            request.Method.Method,
            request.RequestUri?.AbsoluteUri ?? string.Empty,
            body,
            request.Headers.Authorization?.Scheme,
            request.Headers.Authorization?.Parameter,
            request.Content?.Headers.ContentType?.ToString(),
            request.Headers.Accept.Select(static value => value.ToString()).ToArray(),
            headerValues);
        _requests.Enqueue(captured);

        return await _send(request, cancellationToken).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        Interlocked.Increment(ref _disposeCount);
        Interlocked.Exchange(ref _disposed, 1);
        base.Dispose(disposing);
    }
}

public sealed class ReadTrackingContent : HttpContent
{
    private readonly Func<Stream> _streamFactory;
    private readonly long _length;
    private int _streamRequestCount;
    private Stream? _stream;

    public ReadTrackingContent(Func<Stream> streamFactory, long length)
    {
        _streamFactory = streamFactory ?? throw new ArgumentNullException(nameof(streamFactory));
        _length = length;
    }

    public int StreamRequestCount => Volatile.Read(ref _streamRequestCount);

    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _streamRequestCount);
        _stream = _streamFactory();
        return Task.FromResult(_stream);
    }

    protected override async Task SerializeToStreamAsync(
        Stream stream,
        TransportContext? context)
    {
        using var source = _streamFactory();
        await source.CopyToAsync(stream).ConfigureAwait(false);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _length;
        return length >= 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stream?.Dispose();
        }

        base.Dispose(disposing);
    }
}

public sealed class ChunkedMemoryStream : Stream
{
    private readonly ReadOnlyMemory<byte> _data;
    private readonly int _chunkSize;
    private int _offset;
    private int _readCount;
    private int _disposeCount;

    public ChunkedMemoryStream(ReadOnlyMemory<byte> data, int chunkSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        _data = data;
        _chunkSize = chunkSize;
    }

    public int ReadCount => Volatile.Read(ref _readCount);

    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _data.Length;

    public override long Position
    {
        get => _offset;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposeCount) != 0,
            this);

        Interlocked.Increment(ref _readCount);
        if (buffer.IsEmpty || _offset == _data.Length)
        {
            return 0;
        }

        var count = Math.Min(buffer.Length, Math.Min(_data.Length - _offset, _chunkSize));
        _data.Span.Slice(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(
            Volatile.Read(ref _disposeCount) != 0,
            this);

        Interlocked.Increment(ref _readCount);
        if (buffer.IsEmpty || _offset == _data.Length)
        {
            return ValueTask.FromResult(0);
        }

        var count = Math.Min(buffer.Length, Math.Min(_data.Length - _offset, _chunkSize));
        _data.Span.Slice(_offset, count).CopyTo(buffer.Span);
        _offset += count;
        return ValueTask.FromResult(count);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _disposeCount);
        }

        base.Dispose(disposing);
    }
}

public sealed class ScriptedReadStream : Stream
{
    private readonly Func<Memory<byte>, CancellationToken, Task<int>> _read;
    private int _readCount;
    private int _disposeCount;

    public ScriptedReadStream(
        Func<Memory<byte>, CancellationToken, Task<int>> read)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
    }

    public int ReadCount => Volatile.Read(ref _readCount);

    public int DisposeCount => Volatile.Read(ref _disposeCount);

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
    {
        return _read(buffer.AsMemory(offset, count), CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _readCount);
        return new ValueTask<int>(_read(buffer, cancellationToken));
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Increment(ref _disposeCount);
        }

        base.Dispose(disposing);
    }
}
