using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace Remote.Rdp.Native;

internal sealed unsafe class RdpNativeBuffer : IDisposable
{
    private void* _data;
    private int _length;
    private bool _disposed;

    private RdpNativeBuffer(void* data, int length)
    {
        _data = data;
        _length = length;
    }

    internal int Length => _length;

    internal IntPtr Pointer => (IntPtr)_data;

    internal static RdpNativeBuffer FromUtf8(string value)
    {
        var byteCount = RdpTextRules.GetByteCount(value);
        if (byteCount == 0)
        {
            return new RdpNativeBuffer(null, 0);
        }

        var data = NativeMemory.Alloc((nuint)byteCount);
        try
        {
            RdpTextRules.Encode(value, new Span<byte>(data, byteCount));
            return new RdpNativeBuffer(data, byteCount);
        }
        catch
        {
            NativeMemory.Free(data);
            throw;
        }
    }

    internal static RdpNativeBuffer FromBytes(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            return new RdpNativeBuffer(null, 0);
        }

        var data = NativeMemory.Alloc((nuint)value.Length);
        value.CopyTo(new Span<byte>(data, value.Length));
        return new RdpNativeBuffer(data, value.Length);
    }

    internal ReadOnlySpan<byte> GetSpan()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _data is null ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(_data, _length);
    }

    internal void Clear()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_data is not null && _length > 0)
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(_data, _length));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_data is not null && _length > 0)
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(_data, _length));
        }

        NativeMemory.Free(_data);
        _data = null;
        _length = 0;
    }
}

internal sealed class RdpNativeSessionConfig : IDisposable
{
    private readonly RdpNativeBuffer _host;
    private readonly RdpNativeBuffer _username;
    private readonly RdpNativeBuffer _credential;
    private readonly RdpNativeBuffer _domain;
    private readonly RdpNativeBuffer _gatewayHost;
    private readonly RdpNativeBuffer _gatewayUsername;
    private readonly RdpNativeBuffer _gatewayCredential;
    private readonly RdpNativeBuffer _gatewayDomain;

    internal RdpNativeSessionConfig(RdpNativeCreateRequest request)
    {
        RdpNativeBuffer? host = null;
        RdpNativeBuffer? username = null;
        RdpNativeBuffer? credential = null;
        RdpNativeBuffer? domain = null;
        RdpNativeBuffer? gatewayHost = null;
        RdpNativeBuffer? gatewayUsername = null;
        RdpNativeBuffer? gatewayCredential = null;
        RdpNativeBuffer? gatewayDomain = null;
        try
        {
            host = RdpNativeBuffer.FromUtf8(request.Host);
            username = RdpNativeBuffer.FromUtf8(request.Username);
            credential = RdpNativeBuffer.FromBytes(request.Credential.Span);
            domain = RdpNativeBuffer.FromUtf8(request.Domain);
            gatewayHost = RdpNativeBuffer.FromUtf8(request.Gateway?.Host ?? string.Empty);
            gatewayUsername = RdpNativeBuffer.FromUtf8(request.Gateway?.Username ?? string.Empty);
            gatewayCredential = RdpNativeBuffer.FromBytes(
                request.Gateway is null
                    ? ReadOnlySpan<byte>.Empty
                    : request.Gateway.Credential.Span);
            gatewayDomain = RdpNativeBuffer.FromUtf8(request.Gateway?.Domain ?? string.Empty);
        }
        catch
        {
            gatewayDomain?.Dispose();
            gatewayCredential?.Dispose();
            gatewayUsername?.Dispose();
            gatewayHost?.Dispose();
            domain?.Dispose();
            credential?.Dispose();
            username?.Dispose();
            host?.Dispose();
            throw;
        }

        _host = host;
        _username = username;
        _credential = credential;
        _domain = domain;
        _gatewayHost = gatewayHost;
        _gatewayUsername = gatewayUsername;
        _gatewayCredential = gatewayCredential;
        _gatewayDomain = gatewayDomain;

        Value = new RemoteRdpSessionConfigV1
        {
            Size = RemoteRdpSessionConfigV1.FixedSize,
            DesktopWidth = request.DesktopWidth,
            DesktopHeight = request.DesktopHeight,
            UseNla = 1,
            Port = request.Port,
            GatewayPort = request.Gateway?.Port ?? 0,
            Reserved = 0,
            Host = ToSlice(_host),
            Username = ToSlice(_username),
            Credential = ToSlice(_credential),
            Domain = ToSlice(_domain),
            GatewayHost = ToSlice(_gatewayHost),
            GatewayUsername = ToSlice(_gatewayUsername),
            GatewayCredential = ToSlice(_gatewayCredential),
            GatewayDomain = ToSlice(_gatewayDomain)
        };
    }

    internal RemoteRdpSessionConfigV1 Value { get; }

    public void Dispose()
    {
        _credential.Dispose();
        _gatewayCredential.Dispose();
        _host.Dispose();
        _username.Dispose();
        _domain.Dispose();
        _gatewayHost.Dispose();
        _gatewayUsername.Dispose();
        _gatewayDomain.Dispose();
    }

    private static RemoteRdpUtf8SliceV1 ToSlice(RdpNativeBuffer buffer)
    {
        return new RemoteRdpUtf8SliceV1
        {
            Data = buffer.Pointer,
            Length = (nuint)buffer.Length
        };
    }
}
