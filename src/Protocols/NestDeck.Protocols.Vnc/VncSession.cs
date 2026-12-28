using System.Buffers;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using NestDeck.Protocols.Vnc.Audio;
using NestDeck.Protocols.Vnc.FileTransfer;
using NestDeck.Protocols.Vnc.Graphics;
using NestDeck.Protocols.Vnc.Security;
using NestDeck.Protocols.Vnc.Wire;

namespace NestDeck.Protocols.Vnc;

/// <summary>
/// A VNC client session (RFC 6143): handshake, then a receive loop that decodes framebuffer updates into a local
/// framebuffer and requests the next incremental update after each one. Input and clipboard messages are written under
/// one lock, each in a single write.
/// </summary>
public sealed class VncSession : IVncSession
{
    // RFC 6143 §7.1.2 security types, plus VeNCrypt (19) and Apple Remote Desktop (30) from the IANA registry.
    internal const int SecNone = 1, SecVnc = 2, SecVeNCrypt = 19, SecArd = 30;
    internal const int VeNCryptPlain = 256, VeNCryptX509None = 260, VeNCryptX509Vnc = 261, VeNCryptX509Plain = 262;
    private const int MaxReason = 64 * 1024, MaxCutText = 20 * 1024 * 1024;

    private VncClientOptions _options;
    private readonly Stream _transport;
    private Stream _stream;
    private readonly RfbReader _reader;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly VncFramebuffer _framebuffer = new();
    private readonly ExtendedClipboard _clipboard = new();
    private readonly CancellationTokenSource _lifetime = new();
    private RectangleDecoder? _decoder;
    private Task? _receive;
    private VncConnectStage _stage = VncConnectStage.ProtocolVersion;
    private int _minor;
    private string _security = "";
    private bool _tls;
    private string _desktopName = "";
    private uint _screenId, _screenFlags;
    private volatile bool _visible = true, _requestOutstanding, _connected;
    private const uint FenceBlockBefore = 1u << 0, FenceBlockAfter = 1u << 1, FenceRequest = 1u << 31;
    private readonly SemaphoreSlim _updateGate = new(1, 1);   // orders the update-flow state changes and their messages
    private volatile bool _continuousSupported, _continuous, _continuousEverOn;
    private int _disposed;
    private volatile string? _abortReason;

    // LibVNC SupportedMessages: two 256-bit maps (client-to-server, then server-to-client).
    internal const int SupportedMessagesEncoding = unchecked((int)0xFFFE0001);
    private readonly TaskCompletionSource<bool> _fileTransferCapabilities = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile int _fileTransferSupport; // 0 unknown, 1 advertised, -1 explicitly unsupported
    internal TimeSpan FileTransferCapabilityTimeout { get; set; } = TimeSpan.FromSeconds(2);
    private readonly Lock _audioGate = new();
    private VncAudioPlayer? _audio;
    private Exception? _audioFailure;
    private Action<Exception>? _audioHandlers;
    private const int MaxAudioData = 1024 * 1024;

    private VncSession(VncClientOptions options, Stream transport)
    {
        _options = options;
        _transport = transport;
        _stream = transport;
        _reader = new RfbReader(transport);
        Files = options.FileTransfer ? new UltraFileTransfer(SendConnectedAsync, options.Log, EnsureFileTransferSupportedAsync) : null;
    }

    public event Action<Exception>? AudioFailed
    {
        add
        {
            Exception? failure;
            lock (_audioGate)
            {
                _audioHandlers += value;
                failure = _audioFailure;
            }
            if (failure is not null)
            {
                try { value?.Invoke(failure); } catch { /* observers cannot break the session */ }
            }
        }
        remove { lock (_audioGate) { _audioHandlers -= value; } }
    }

    public bool AudioActive { get; private set; }
    public IVncFileTransfer? FileTransfer => Files;
    internal UltraFileTransfer? Files { get; }

    public event Action? FrameAvailable;
    public event Action<Exception?>? Disconnected;
    public event Action<VncPointer>? PointerChanged;
    public event Action<string>? ClipboardReceived;
    public event Action? InfoChanged;

    public bool IsConnected => _connected;
    public VncSessionInfo Info => new($"3.{_minor}", _security, _desktopName, _tls);
    public string LastEncoding { get; private set; } = "";
    public bool CanResize { get; private set; }
    public bool SupportsScanCodes { get; private set; }

    /// <summary>The desktop size from ServerInit (and later resizes).</summary>
    public int DesktopWidth => _framebuffer.Width;
    public int DesktopHeight => _framebuffer.Height;

    /// <summary>Connects, authenticates and starts receiving. Failures are <see cref="VncConnectionException"/>,
    /// <see cref="VncAuthenticationException"/>, <see cref="VncSecurityUnsupportedException"/> or
    /// <see cref="VncCertificateRejectedException"/>.</summary>
    public static async Task<VncSession> ConnectAsync(VncClientOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            return await ConnectOnceAsync(options, avoidVeNCrypt: false, ct).ConfigureAwait(false);
        }
        catch (VeNCryptUnusableException ex) when (options.Security == VncSecurity.Auto)
        {
            // Auto chose VeNCrypt, but the server only offers subtypes this client cannot complete (anonymous TLS, which
            // .NET's TLS stacks do not implement): connect again and take the next type the server offered.
            options.Log?.Invoke($"VNC {options.Host}:{options.Port}: {ex.Message}; reconnecting with another security type.");
            return await ConnectOnceAsync(options, avoidVeNCrypt: true, ct).ConfigureAwait(false);
        }
    }

    private static async Task<VncSession> ConnectOnceAsync(VncClientOptions options, bool avoidVeNCrypt, CancellationToken ct)
    {
        Stream stream;
        try
        {
            stream = options.Dialer is { } dial
                ? await dial(options.Host, options.Port, ct).ConfigureAwait(false)
                : await DialDirectAsync(options.Host, options.Port, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new VncConnectionException(VncConnectStage.Transport, ex.Message, ex);
        }

        var session = new VncSession(options, stream);
        try
        {
            await session.HandshakeAsync(avoidVeNCrypt, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException or VncConnectionException or VncAuthenticationException
                or VncSecurityUnsupportedException or VncCertificateRejectedException or VeNCryptUnusableException)
            {
                throw;
            }
            throw new VncConnectionException(session._stage, ex is EndOfStreamException ? "the server closed the connection" : ex.Message, ex);
        }

        session.Start();
        return session;
    }

    private static async Task<Stream> DialDirectAsync(string host, int port, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
            return client.GetStream();
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ---------------------------------------------------------------- handshake

    private async Task HandshakeAsync(bool avoidVeNCrypt, CancellationToken ct)
    {
        _stage = VncConnectStage.ProtocolVersion;
        byte[] version = await _reader.BytesAsync(12, ct).ConfigureAwait(false);
        string text = Encoding.ASCII.GetString(version);
        if (!text.StartsWith("RFB ", StringComparison.Ordinal) || text[7] != '.' || text[11] != '\n'
            || !int.TryParse(text.AsSpan(4, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            || !int.TryParse(text.AsSpan(8, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
        {
            throw new VncConnectionException(VncConnectStage.ProtocolVersion, "the server is not a VNC (RFB) server");
        }

        // 3.889 is Apple's 3.8; 3.4–3.6 (UltraVNC and friends) speak 3.3. Anything newer than 3.8 is answered with 3.8.
        _minor = major > 3 || minor >= 8 ? 8 : minor == 7 ? 7 : 3;
        await SendAsync(Encoding.ASCII.GetBytes($"RFB 003.00{_minor}\n"), ct).ConfigureAwait(false);

        _stage = VncConnectStage.Security;
        int type;
        if (_minor == 3)
        {
            type = (int)await _reader.U32Async(ct).ConfigureAwait(false);
            if (type == 0)
            {
                throw new VncConnectionException(VncConnectStage.Security, await ReasonAsync(ct).ConfigureAwait(false));
            }
            if (Choose([type], avoidVeNCrypt) != type)
            {
                throw Unsupported([type]);
            }
        }
        else
        {
            int count = await _reader.U8Async(ct).ConfigureAwait(false);
            if (count == 0)
            {
                throw new VncConnectionException(VncConnectStage.Security, await ReasonAsync(ct).ConfigureAwait(false));
            }

            byte[] offered = await _reader.BytesAsync(count, ct).ConfigureAwait(false);
            int[] types = [.. offered.Select(static b => (int)b)];
            type = Choose(types, avoidVeNCrypt);
            if (type == 0)
            {
                throw Unsupported(types);
            }
            await SendAsync(new[] { (byte)type }, ct).ConfigureAwait(false);
        }

        _stage = VncConnectStage.Authentication;
        bool result = true;
        switch (type)
        {
            case SecNone:
                _security = "None";
                result = _minor == 8;   // 3.3 and 3.7 send no SecurityResult for None
                break;
            case SecVnc:
                _security = "VNC";
                await VncChallengeAsync(ct).ConfigureAwait(false);
                break;
            case SecArd:
                _security = "Apple Remote Desktop";
                await AppleAsync(ct).ConfigureAwait(false);
                break;
            case SecVeNCrypt:
                await VeNCryptAsync(ct).ConfigureAwait(false);
                break;
        }

        if (result)
        {
            uint status = await _reader.U32Async(ct).ConfigureAwait(false);
            if (status != 0)
            {
                string? reason = _minor == 8 ? await ReasonAsync(ct).ConfigureAwait(false) : null;
                throw new VncAuthenticationException(status == 2 && reason is null ? "too many authentication attempts" : reason);
            }
        }

        _stage = VncConnectStage.Initialization;
        await SendAsync(new[] { _options.Shared ? (byte)1 : (byte)0 }, ct).ConfigureAwait(false);
        int width = await _reader.U16Async(ct).ConfigureAwait(false), height = await _reader.U16Async(ct).ConfigureAwait(false);
        await _reader.SkipAsync(16, ct).ConfigureAwait(false);   // the server's pixel format: replaced below
        _desktopName = await StringAsync(ct).ConfigureAwait(false);
        _framebuffer.Resize(Math.Max(1, width), Math.Max(1, height));
        _decoder = new RectangleDecoder(_framebuffer, _options.JpegDecoder);

        await SendAsync(SetPixelFormat(), ct).ConfigureAwait(false);
        await SendAsync(SetEncodings(), ct).ConfigureAwait(false);
        await RequestUpdateAsync(incremental: false, ct).ConfigureAwait(false);
        _connected = true;
        _options = WithoutPassword(_options);
        _options.Log?.Invoke($"VNC {_options.Host}:{_options.Port}: RFB 3.{_minor}, security {_security}{(_tls ? " over TLS" : "")}, desktop {width}×{height} \"{_desktopName}\".");
    }

    private static VncClientOptions WithoutPassword(VncClientOptions options) => new()
    {
        Host = options.Host,
        Port = options.Port,
        Username = options.Username,
        Password = "",
        Security = options.Security,
        Shared = options.Shared,
        Encoding = options.Encoding,
        JpegQuality = options.JpegQuality,
        CompressionLevel = options.CompressionLevel,
        CertificatePin = options.CertificatePin,
        CertificateHost = options.CertificateHost,
        Dialer = options.Dialer,
        JpegDecoder = options.JpegDecoder,
        ContinuousUpdates = options.ContinuousUpdates,
        AudioPlayback = options.AudioPlayback,
        FileTransfer = options.FileTransfer,
        AllowUnadvertisedFileTransfer = options.AllowUnadvertisedFileTransfer,
        AudioOutputFactory = options.AudioOutputFactory,
        Log = options.Log
    };

    /// <summary>
    /// The security type to use (0 = none acceptable). Auto prefers VeNCrypt (TLS with a certificate), then Apple
    /// Remote Desktop when a user name is given, then VNC authentication, then None, then ARD without a user name (it
    /// will ask for one).
    /// </summary>
    internal int Choose(IReadOnlyList<int> offered, bool avoidVeNCrypt)
    {
        bool Has(int t) => offered.Contains(t);
        return _options.Security switch
        {
            VncSecurity.None => Has(SecNone) ? SecNone : 0,
            VncSecurity.VncAuthentication => Has(SecVnc) ? SecVnc : 0,
            VncSecurity.VeNCrypt => Has(SecVeNCrypt) && _minor >= 7 ? SecVeNCrypt : 0,
            VncSecurity.AppleRemoteDesktop => Has(SecArd) && _minor >= 7 ? SecArd : 0,
            _ when Has(SecVeNCrypt) && _minor >= 7 && !avoidVeNCrypt => SecVeNCrypt,
            _ when Has(SecArd) && _minor >= 7 && _options.Username.Length > 0 => SecArd,
            _ when Has(SecVnc) => SecVnc,
            _ when Has(SecNone) => SecNone,
            _ when Has(SecArd) && _minor >= 7 => SecArd,
            _ => 0
        };
    }

    private VncSecurityUnsupportedException Unsupported(IReadOnlyList<int> offered) => new(offered,
        $"The server offers security type(s) {string.Join(", ", offered.Select(SecurityName))}, none of which {(_options.Security == VncSecurity.Auto ? "this client supports" : "matches the chosen security")}.");

    internal static string SecurityName(int type) => type switch
    {
        SecNone => "None (1)",
        SecVnc => "VNC authentication (2)",
        5 or 6 => $"RA2 ({type})",
        16 => "Tight (16)",
        17 => "UltraVNC (17)",
        18 => "TLS (18)",
        SecVeNCrypt => "VeNCrypt (19)",
        SecArd => "Apple Remote Desktop (30)",
        113 => "MS-Logon II (113)",
        _ => type.ToString(CultureInfo.InvariantCulture)
    };

    private async Task VncChallengeAsync(CancellationToken ct)
    {
        if (_options.Password.Length == 0)
        {
            throw new VncAuthenticationException(null, credentialsMissing: true);
        }

        byte[] challenge = await _reader.BytesAsync(16, ct).ConfigureAwait(false);
        await SendAsync(VncAuthentication.Respond(challenge, _options.Password), ct).ConfigureAwait(false);
    }

    private async Task AppleAsync(CancellationToken ct)
    {
        if (_options.Username.Length == 0 || _options.Password.Length == 0)
        {
            throw new VncAuthenticationException(null, credentialsMissing: true, usernameRequired: true);
        }

        ushort generator = await _reader.U16Async(ct).ConfigureAwait(false);
        int keyLength = await _reader.U16Async(ct).ConfigureAwait(false);
        if (keyLength is < 16 or > 1024)
        {
            throw new VncProtocolException("Apple Remote Desktop key length is out of range.");
        }

        byte[] prime = await _reader.BytesAsync(keyLength, ct).ConfigureAwait(false);
        byte[] serverKey = await _reader.BytesAsync(keyLength, ct).ConfigureAwait(false);
        await SendAsync(AppleRemoteDesktop.Respond(generator, prime, serverKey, _options.Username, _options.Password), ct).ConfigureAwait(false);
    }

    /// <summary>VeNCrypt (security type 19): version 0.2, a subtype list, then optionally TLS and the inner authentication.</summary>
    private async Task VeNCryptAsync(CancellationToken ct)
    {
        int major = await _reader.U8Async(ct).ConfigureAwait(false), minor = await _reader.U8Async(ct).ConfigureAwait(false);
        if (major != 0 || minor < 2)
        {
            throw new VncConnectionException(VncConnectStage.Security, $"VeNCrypt version {major}.{minor} is not supported (0.2 is required)");
        }

        await SendAsync(new byte[] { 0, 2 }, ct).ConfigureAwait(false);
        if (await _reader.U8Async(ct).ConfigureAwait(false) != 0)
        {
            throw new VncConnectionException(VncConnectStage.Security, "the server refused VeNCrypt version 0.2");
        }

        int count = await _reader.U8Async(ct).ConfigureAwait(false);
        var subtypes = new List<int>(count);
        for (int i = 0; i < count; i++) { subtypes.Add((int)await _reader.U32Async(ct).ConfigureAwait(false)); }

        bool hasUser = _options.Username.Length > 0, hasPassword = _options.Password.Length > 0;
        bool Has(int t) => subtypes.Contains(t);
        // TLS with an X.509 certificate first, matching the credentials given; anonymous TLS (257–259) cannot be done
        // with .NET's TLS stacks, and Plain (256) would send the password in the clear, so neither is chosen.
        int chosen = hasUser && Has(VeNCryptX509Plain) ? VeNCryptX509Plain
            : hasPassword && Has(VeNCryptX509Vnc) ? VeNCryptX509Vnc
            : Has(VeNCryptX509None) ? VeNCryptX509None
            : Has(VeNCryptX509Vnc) ? VeNCryptX509Vnc
            : Has(VeNCryptX509Plain) ? VeNCryptX509Plain
            : _options.Security == VncSecurity.Auto && Has(SecVnc) ? SecVnc
            : _options.Security == VncSecurity.Auto && Has(SecNone) ? SecNone
            : 0;
        if (chosen == 0)
        {
            string list = string.Join(", ", subtypes.Select(static s => s.ToString(CultureInfo.InvariantCulture)));
            throw _options.Security == VncSecurity.Auto
                ? new VeNCryptUnusableException($"VeNCrypt offers only subtypes {list} (anonymous TLS or plain text)")
                : new VncSecurityUnsupportedException(subtypes, $"VeNCrypt offers subtypes {list}; this client needs an X.509 TLS subtype (260–262).");
        }

        byte[] subtype = new byte[4];
        {
            var subtypeWriter = new RfbWriter(subtype);
            subtypeWriter.U32((uint)chosen);
        }
        await SendAsync(subtype, ct).ConfigureAwait(false);
        if (chosen >= VeNCryptX509None)
        {
            if (await _reader.U8Async(ct).ConfigureAwait(false) != 1)
            {
                throw new VncConnectionException(VncConnectStage.Tls, "the server refused the TLS subtype it offered");
            }

            _stage = VncConnectStage.Tls;
            SslStream tls = await VncTls.AuthenticateAsync(_transport, _options.CertificateHost ?? _options.Host, _options.CertificatePin, ct).ConfigureAwait(false);
            _stream = tls;
            _reader.Rebase(tls);
            _tls = true;
            _stage = VncConnectStage.Authentication;
        }

        switch (chosen)
        {
            case VeNCryptX509None:
            case SecNone:
                _security = "VeNCrypt (None)";
                break;
            case VeNCryptX509Vnc:
            case SecVnc:
                _security = "VeNCrypt (VNC)";
                await VncChallengeAsync(ct).ConfigureAwait(false);
                break;
            case VeNCryptX509Plain:
                _security = "VeNCrypt (Plain)";
                if (!hasUser || !hasPassword) { throw new VncAuthenticationException(null, credentialsMissing: true, usernameRequired: true); }
                byte[] user = Encoding.UTF8.GetBytes(_options.Username), password = Encoding.UTF8.GetBytes(_options.Password);
                byte[] credentials = new byte[8 + user.Length + password.Length];
                {
                    var credentialsWriter = new RfbWriter(credentials);
                    credentialsWriter.U32((uint)user.Length);
                    credentialsWriter.U32((uint)password.Length);
                    credentialsWriter.Bytes(user);
                    credentialsWriter.Bytes(password);
                }
                await SendAsync(credentials, ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task<string> ReasonAsync(CancellationToken ct)
    {
        string reason = await StringAsync(ct).ConfigureAwait(false);
        return reason.Length == 0 ? "no reason given" : reason;
    }

    /// <summary>A u32-length string: UTF-8 when valid (as current servers send), Latin-1 otherwise.</summary>
    private async Task<string> StringAsync(CancellationToken ct)
    {
        uint length = await _reader.U32Async(ct).ConfigureAwait(false);
        if (length > MaxReason)
        {
            throw new VncProtocolException($"The server sent a {length}-byte string.");
        }

        byte[] bytes = await _reader.BytesAsync((int)length, ct).ConfigureAwait(false);
        return Decode(bytes);
    }

    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    // ---------------------------------------------------------------- client messages

    /// <summary>32 bpp, depth 24, little-endian true colour, 8 bits per channel, red at 16: B, G, R, X in memory.</summary>
    internal static byte[] SetPixelFormat()
    {
        byte[] message = new byte[20];
        var writer = new RfbWriter(message);
        writer.U8(0);
        writer.Zeros(3);
        writer.U8(32);
        writer.U8(24);
        writer.U8(0);
        writer.U8(1);
        writer.U16(255);
        writer.U16(255);
        writer.U16(255);
        writer.U8(16);
        writer.U8(8);
        writer.U8(0);
        writer.Zeros(3);
        return message;
    }

    internal int[] Encodings()
    {
        var list = new List<int> { VncEncoding.CopyRect };
        int[] preferred = _options.Encoding switch
        {
            VncEncodingPreference.Zrle => [VncEncoding.Zrle, VncEncoding.Tight, VncEncoding.Hextile, VncEncoding.Rre],
            VncEncodingPreference.Hextile => [VncEncoding.Hextile, VncEncoding.Zrle, VncEncoding.Tight, VncEncoding.Rre],
            VncEncodingPreference.Raw => [],
            _ => [VncEncoding.Tight, VncEncoding.Zrle, VncEncoding.Hextile, VncEncoding.Rre]
        };
        list.AddRange(preferred);
        list.Add(VncEncoding.Raw);
        if (_options.JpegDecoder is not null && _options.JpegQuality is { } quality && _options.Encoding != VncEncodingPreference.Raw)
        {
            list.Add(VncEncoding.JpegQuality0 + Math.Clamp(quality, 0, 9));
        }
        list.Add(VncEncoding.CompressLevel0 + Math.Clamp(_options.CompressionLevel, 0, 9));
        list.AddRange([VncEncoding.ExtendedDesktopSize, VncEncoding.DesktopSize, VncEncoding.LastRect, VncEncoding.Cursor,
            VncEncoding.DesktopName, VncEncoding.QemuExtendedKey, VncEncoding.ExtendedClipboard]);
        if (_options.AudioPlayback) { list.Add(VncEncoding.QemuAudio); }
        if (_options.ContinuousUpdates) { list.AddRange([VncEncoding.Fence, VncEncoding.ContinuousUpdates]); }
        if (Files is not null) { list.Add(SupportedMessagesEncoding); }
        return [.. list];
    }

    private byte[] SetEncodings()
    {
        int[] encodings = Encodings();
        byte[] message = new byte[4 + encodings.Length * 4];
        var writer = new RfbWriter(message);
        writer.U8(2);
        writer.Zeros(1);
        writer.U16(encodings.Length);
        foreach (int encoding in encodings) { writer.S32(encoding); }
        return message;
    }

    private async Task RequestUpdateAsync(bool incremental, CancellationToken ct)
    {
        _requestOutstanding = true;
        byte[] message = ArrayPool<byte>.Shared.Rent(10);
        {
            var writer = new RfbWriter(message.AsSpan(0, 10));
            writer.U8(3);
            writer.U8(incremental ? 1 : 0);
            writer.U16(0);
            writer.U16(0);
            writer.U16(_framebuffer.Width);
            writer.U16(_framebuffer.Height);
        }
        await SendPooledAsync(message, 10, ct).ConfigureAwait(false);
    }

    private Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct) =>
        SendCoreAsync(message, null, ct);

    private async Task SendCoreAsync(ReadOnlyMemory<byte> message, byte[]? pooledOwner, CancellationToken ct)
    {
        try
        {
            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Recheck after waiting for the writer: a negative capability may have arrived during a legacy opt-in.
                if (!message.IsEmpty && message.Span[0] == UltraFileTransfer.MessageType
                    && (_fileTransferSupport < 0 || (_fileTransferSupport == 0 && !_options.AllowUnadvertisedFileTransfer)))
                {
                    throw new VncFileTransferException(VncFileTransferError.Unsupported,
                        "The server has not advertised compatible UltraVNC file transfer. No file-transfer request was sent.");
                }
                await _stream.WriteAsync(message, ct).ConfigureAwait(false);
                await _stream.FlushAsync(ct).ConfigureAwait(false);
            }
            finally { _ = _writeGate.Release(); }
        }
        finally
        {
            if (pooledOwner is not null) { ArrayPool<byte>.Shared.Return(pooledOwner); }
        }
    }

    private Task SendConnectedAsync(byte[] message, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!_connected)
        {
            throw new InvalidOperationException("The VNC session is not connected.");
        }
        return SendAsync(message, ct);
    }

    private Task SendConnectedPooledAsync(byte[] buffer, int length, CancellationToken ct)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (!_connected)
            {
                throw new InvalidOperationException("The VNC session is not connected.");
            }
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }

        return SendPooledAsync(buffer, length, ct);
    }

    private Task SendPooledAsync(byte[] buffer, int length, CancellationToken ct) =>
        SendCoreAsync(buffer.AsMemory(0, length), buffer, ct);

    /// <summary>Unknown client messages can terminate RFB; never probe type 7 on an unconfirmed desktop connection.</summary>
    private async Task EnsureFileTransferSupportedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        bool supported;
        try
        {
            supported = await _fileTransferCapabilities.Task.WaitAsync(FileTransferCapabilityTimeout, linked.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // No response is unknown, not proof of support. A legacy override is only for a server the user knows.
            supported = _fileTransferCapabilities.Task.IsCompletedSuccessfully
                ? _fileTransferCapabilities.Task.Result : _options.AllowUnadvertisedFileTransfer;
        }
        if (!_connected)
        {
            throw new VncFileTransferException(VncFileTransferError.Disconnected, "The VNC session ended.");
        }
        if (_fileTransferSupport < 0 || (!supported && _fileTransferSupport != 1))
        {
            throw new VncFileTransferException(VncFileTransferError.Unsupported,
                "The server has not advertised compatible UltraVNC file transfer. No file-transfer request was sent; the desktop remains connected.");
        }
    }

    public Task KeyAsync(uint keysym, uint scanCode, bool down, CancellationToken ct = default)
    {
        bool extended = SupportsScanCodes && scanCode != 0;
        int length = extended ? 12 : 8;
        byte[] message = ArrayPool<byte>.Shared.Rent(length);
        var writer = new RfbWriter(message.AsSpan(0, length));
        if (extended)
        {
            // QEMU Extended Key Event: the XT scan code, with an E0 prefix carried as the high bit of the low byte.
            uint xt = (scanCode & 0x100) != 0 ? 0x80 | (scanCode & 0x7F) : scanCode & 0x7F;
            writer.U8(255);
            writer.U8(0);
            writer.U16(down ? 1 : 0);
            writer.U32(keysym);
            writer.U32(xt);
        }
        else
        {
            writer.U8(4);
            writer.U8(down ? 1 : 0);
            writer.Zeros(2);
            writer.U32(keysym);
        }
        return SendConnectedPooledAsync(message, length, ct);
    }

    public Task PointerAsync(VncButtons buttons, int x, int y, CancellationToken ct = default)
    {
        int px = Math.Clamp(x, 0, Math.Max(0, _framebuffer.Width - 1)), py = Math.Clamp(y, 0, Math.Max(0, _framebuffer.Height - 1));
        byte[] message = ArrayPool<byte>.Shared.Rent(6);
        var writer = new RfbWriter(message.AsSpan(0, 6));
        writer.U8(5);
        writer.U8((byte)buttons);
        writer.U16(px);
        writer.U16(py);
        return SendConnectedPooledAsync(message, 6, ct);
    }

    public Task SendClipboardAsync(string text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        int textSize = ExtendedClipboard.TextSize(text);
        _clipboard.LocalText = text;
        if (_clipboard.Enabled)
        {
            // Announce and let the server pull it; a server without Notify takes the text at once.
            if ((_clipboard.ServerActions & ExtendedClipboard.Notify) != 0)
            {
                return SendConnectedAsync(ExtendedClipboard.NotifyMessage(true), ct);
            }
            if ((_clipboard.ServerActions & ExtendedClipboard.Provide) != 0)
            {
                if (textSize > _clipboard.ServerMaxText)
                {
                    throw new InvalidOperationException("The server cannot receive this clipboard text without requesting it and does not support Notify.");
                }
                return SendConnectedAsync(_clipboard.ProvideMessage(text), ct);
            }
        }

        // ClientCutText is Latin-1 with LF line endings; characters outside Latin-1 become '?'.
        byte[] message = ArrayPool<byte>.Shared.Rent(8 + text.Length);
        int payloadLength = WriteClientCutText(message, text);
        return SendConnectedPooledAsync(message, 8 + payloadLength, ct);
    }

    private static int WriteClientCutText(byte[] buffer, string text)
    {
        Span<byte> payload = buffer.AsSpan(8, text.Length);
        int payloadLength = 0;
        for (int index = 0; index < text.Length;)
        {
            int lineEnding = ExtendedClipboard.LineEndingLength(text, index);
            if (lineEnding != 0)
            {
                payload[payloadLength++] = (byte)'\n';
                index += lineEnding;
                continue;
            }

            char value = text[index++];
            payload[payloadLength++] = value <= 'ÿ' ? (byte)value : (byte)'?';
        }

        var writer = new RfbWriter(buffer.AsSpan(0, 8));
        writer.U8(6);
        writer.Zeros(3);
        writer.U32((uint)payloadLength);
        return payloadLength;
    }

    public Task RequestResizeAsync(int width, int height, CancellationToken ct = default)
    {
        if (!CanResize || width < 1 || height < 1 || (width == _framebuffer.Width && height == _framebuffer.Height))
        {
            return Task.CompletedTask;
        }

        width = Math.Min(width, VncFramebuffer.MaxSide);
        height = Math.Min(height, VncFramebuffer.MaxSide);
        // SetDesktopSize (251) with one screen covering the whole desktop, keeping the id the server gave its screen.
        byte[] message = ArrayPool<byte>.Shared.Rent(24);
        var writer = new RfbWriter(message.AsSpan(0, 24));
        writer.U8(251);
        writer.Zeros(1);
        writer.U16(width);
        writer.U16(height);
        writer.U8(1);
        writer.Zeros(1);
        writer.U32(_screenId);
        writer.U16(0);
        writer.U16(0);
        writer.U16(width);
        writer.U16(height);
        writer.U32(_screenFlags);
        return SendConnectedPooledAsync(message, 24, ct);
    }

    public async Task SetDisplayUpdatesAsync(bool visible, CancellationToken ct = default)
    {
        await _updateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _visible = visible;
            if (!_connected) { return; }
            if (!visible)
            {
                // Stop the server pushing to a hidden tab; it keeps tracking what changes and sends that once re-enabled.
                if (_continuous) { await SetContinuousAsync(false, ct).ConfigureAwait(false); }
            }
            else if (_continuousSupported && _options.ContinuousUpdates)
            {
                if (!_continuous) { await SetContinuousAsync(true, ct).ConfigureAwait(false); }
            }
            else if (!_requestOutstanding)
            {
                await RequestUpdateAsync(incremental: true, ct).ConfigureAwait(false);
            }
        }
        finally { _ = _updateGate.Release(); }
    }

    /// <summary>The server pushes updates on its own (Continuous Updates are on).</summary>
    public bool ContinuousUpdatesActive => _continuous;

    public VncFrameCopy CopyFrame(Span<byte> destination, int stride, int width, int height, bool full = false) =>
        _framebuffer.CopyTo(destination, stride, width, height, full);

    // ---------------------------------------------------------------- receive loop

    private void Start() => _receive = Task.Run(ReceiveLoopAsync);

    private async Task ReceiveLoopAsync()
    {
        CancellationToken ct = _lifetime.Token;
        Exception? failure;
        try
        {
            while (true)
            {
                int type = await _reader.U8Async(ct).ConfigureAwait(false);
                switch (type)
                {
                    case 0: await FramebufferUpdateAsync(ct).ConfigureAwait(false); break;
                    case 1:   // SetColourMapEntries: never used with a true-colour pixel format; skip it
                        await _reader.SkipAsync(1, ct).ConfigureAwait(false);
                        _ = await _reader.U16Async(ct).ConfigureAwait(false);
                        await _reader.SkipAsync(await _reader.U16Async(ct).ConfigureAwait(false) * 6L, ct).ConfigureAwait(false);
                        break;
                    case 2: break;   // Bell
                    case 3: await ServerCutTextAsync(ct).ConfigureAwait(false); break;
                    case UltraFileTransfer.MessageType when Files is not null:
                        await Files.ReceiveAsync(_reader, ct).ConfigureAwait(false);
                        break;
                    case 150: await EndOfContinuousUpdatesAsync(ct).ConfigureAwait(false); break;
                    case 248: await ServerFenceAsync(ct).ConfigureAwait(false); break;
                    case 255: await QemuServerMessageAsync(ct).ConfigureAwait(false); break;
                    default: throw new VncProtocolException($"The server sent message type {type}, which this client does not know.");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Files?.Close(null); return; }
        catch (ObjectDisposedException) when (_disposed != 0) { Files?.Close(null); return; }
        catch (Exception ex) when (Files?.AccessPending == true && ex is EndOfStreamException or IOException or SocketException && _abortReason is null)
        {
            // Closed right after the file-transfer request: the server does not have it (TigerVNC, QEMU) or has it off
            // (LibVNC drops the client). Not a network failure, so the tab does not reconnect on its own.
            if (_disposed != 0) { Files.Close(null); return; }
            failure = new VncFileTransferUnsupportedException("The server closed the connection when file transfer was requested.");
        }
        catch (Exception) when (_abortReason is { } reason)
        {
            // Abort closed the transport under the read: report the reason as a lost connection, so the tab reconnects.
            if (_disposed != 0) { return; }
            failure = new VncConnectionLostException(reason);
        }
        catch (EndOfStreamException) { failure = null; }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            if (_disposed != 0) { return; }
            failure = new VncConnectionLostException(ex.Message, ex);
        }
        catch (Exception ex)
        {
            if (_disposed != 0) { return; }
            failure = ex is VncProtocolException ? ex : new VncProtocolException(ex.Message, ex);
        }

        _connected = false;
        _ = _fileTransferCapabilities.TrySetResult(false);
        Files?.Close(null);
        if (_disposed == 0)
        {
            try { Disconnected?.Invoke(failure); } catch { /* observers must not break the loop's exit */ }
        }
    }

    // ---------------------------------------------------------------- QEMU audio

    /// <summary>
    /// The server confirmed the QEMU Audio pseudo-encoding (a rectangle with encoding -259; QEMU fills in the desktop size,
    /// which means nothing here): set the format, then enable capture. Only once per connection.
    /// </summary>
    private async Task EnableAudioAsync(CancellationToken ct)
    {
        if (!_options.AudioPlayback || _audio is not null || _audioFailure is not null) { return; }
        _audio = new VncAudioPlayer(_options.AudioOutputFactory ?? (() => AudioOutput.Create(_options.Log)), FailAudio, _options.Log);
        // QEMU audio client message: 255, submessage 1, operation u16 (2 set-format: u8 sample format 3 = S16, u8 channels,
        // u32 frequency; 0 enable). Samples come little-endian, QEMU's default.
        AudioFormat format = VncAudioPlayer.Format;
        byte[] setFormat = ArrayPool<byte>.Shared.Rent(10);
        {
            var formatWriter = new RfbWriter(setFormat.AsSpan(0, 10));
            formatWriter.U8(255);
            formatWriter.U8(1);
            formatWriter.U16(2);
            formatWriter.U8(3);
            formatWriter.U8(format.Channels);
            formatWriter.U32(format.SampleRate);
        }
        await SendPooledAsync(setFormat, 10, ct).ConfigureAwait(false);

        byte[] enable = ArrayPool<byte>.Shared.Rent(4);
        {
            var enableWriter = new RfbWriter(enable.AsSpan(0, 4));
            enableWriter.U8(255);
            enableWriter.U8(1);
            enableWriter.U16(0);
        }
        await SendPooledAsync(enable, 4, ct).ConfigureAwait(false);
        AudioActive = true;
        _options.Log?.Invoke($"VNC {_options.Host}:{_options.Port}: QEMU audio enabled (S16 stereo {format.SampleRate} Hz).");
        InfoChanged?.Invoke();
    }

    /// <summary>QEMU server message (255): submessage 1 is audio — operation 0 end, 1 begin, 2 data (u32 length + PCM).</summary>
    private async Task QemuServerMessageAsync(CancellationToken ct)
    {
        int submessage = await _reader.U8Async(ct).ConfigureAwait(false);
        if (submessage != 1)
        {
            throw new VncProtocolException($"The server sent QEMU server message {submessage}, which this client does not know.");
        }

        int operation = await _reader.U16Async(ct).ConfigureAwait(false);
        switch (operation)
        {
            case 0: _audio?.Flush(); break;
            case 1: break;
            case 2:
                uint length = await _reader.U32Async(ct).ConfigureAwait(false);
                if (length > MaxAudioData)
                {
                    throw new VncProtocolException($"The server sent a {length}-byte audio buffer.");
                }
                if (length % (uint)VncAudioPlayer.Format.BlockAlign != 0)
                {
                    // Not whole frames: the stream can no longer be played in step, but the desktop is fine.
                    await _reader.SkipAsync(length, ct).ConfigureAwait(false);
                    if (_audio is not null) { FailAudio(new VncProtocolException($"The server sent a {length}-byte audio buffer, which is not whole frames.")); }
                    break;
                }
                if (_audio is { } player && _audioFailure is null)
                {
                    player.Push(await _reader.BytesAsync((int)length, ct).ConfigureAwait(false));
                }
                else
                {
                    await _reader.SkipAsync(length, ct).ConfigureAwait(false);
                }
                break;
            default:
                throw new VncProtocolException($"The server sent QEMU audio operation {operation}, which this client does not know.");
        }
    }

    private void FailAudio(Exception error)
    {
        Action<Exception>? handlers;
        lock (_audioGate)
        {
            if (_audioFailure is not null) { return; }
            _audioFailure = error;
            handlers = _audioHandlers;
        }
        AudioActive = false;
        _options.Log?.Invoke($"VNC {_options.Host}:{_options.Port}: audio playback stopped: {error.Message}");
        // Stop the server capturing for nobody; the desktop goes on.
        if (_connected && _disposed == 0)
        {
            try
            {
                byte[] message = new byte[4];
                var writer = new RfbWriter(message);
                writer.U8(255);
                writer.U8(1);
                writer.U16(1);
                _ = SendAsync(message, _lifetime.Token)
                    .ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            catch (ObjectDisposedException) { /* disposed meanwhile: nothing left to stop */ }
        }
        try { handlers?.Invoke(error); } catch { /* observers cannot break the session */ }
        try { InfoChanged?.Invoke(); } catch { /* ditto */ }
    }

    private async Task FramebufferUpdateAsync(CancellationToken ct)
    {
        _requestOutstanding = false;
        await _reader.SkipAsync(1, ct).ConfigureAwait(false);
        int count = await _reader.U16Async(ct).ConfigureAwait(false);
        bool pixels = false;
        for (int i = 0; count == 0xFFFF || i < count; i++)
        {
            int x = await _reader.U16Async(ct).ConfigureAwait(false), y = await _reader.U16Async(ct).ConfigureAwait(false);
            int width = await _reader.U16Async(ct).ConfigureAwait(false), height = await _reader.U16Async(ct).ConfigureAwait(false);
            int encoding = await _reader.S32Async(ct).ConfigureAwait(false);
            switch (encoding)
            {
                case VncEncoding.Raw or VncEncoding.CopyRect or VncEncoding.Rre or VncEncoding.Hextile or VncEncoding.Zrle or VncEncoding.Tight:
                    await _decoder!.DecodeAsync(_reader, encoding, x, y, width, height, ct).ConfigureAwait(false);
                    if (encoding != VncEncoding.CopyRect) { LastEncoding = VncEncoding.Name(encoding); }
                    pixels = true;
                    break;
                case VncEncoding.LastRect:
                    break;   // ends the update (below): its rectangle count was 0xFFFF
                case VncEncoding.DesktopSize:
                    _framebuffer.Resize(width, height);
                    await FollowResizeAsync(ct).ConfigureAwait(false);
                    pixels = true;
                    break;
                case VncEncoding.ExtendedDesktopSize:
                    await ExtendedDesktopSizeAsync(x, y, width, height, ct).ConfigureAwait(false);
                    pixels = true;
                    break;
                case VncEncoding.Cursor:
                    VncPointer pointer = await RectangleDecoder.CursorAsync(_reader, x, y, width, height, ct).ConfigureAwait(false);
                    PointerChanged?.Invoke(pointer);
                    break;
                case SupportedMessagesEncoding when Files is not null:
                    byte[] messages = await _reader.BytesAsync(64, ct).ConfigureAwait(false);
                    const int fileType = UltraFileTransfer.MessageType;
                    bool supportsFiles = (messages[fileType / 8] & (1 << (fileType % 8))) != 0
                        && (messages[32 + fileType / 8] & (1 << (fileType % 8))) != 0;
                    _fileTransferSupport = supportsFiles ? 1 : -1;
                    _ = _fileTransferCapabilities.TrySetResult(supportsFiles);
                    break;
                case VncEncoding.QemuExtendedKey:
                    SupportsScanCodes = true;
                    break;
                case VncEncoding.QemuAudio:
                    await EnableAudioAsync(ct).ConfigureAwait(false);
                    break;
                case VncEncoding.DesktopName:
                    _desktopName = await StringAsync(ct).ConfigureAwait(false);
                    InfoChanged?.Invoke();
                    break;
                default:
                    throw new VncProtocolException($"The server used encoding {encoding}, which this client did not ask for.");
            }

            if (encoding == VncEncoding.LastRect) { break; }
        }

        if (pixels) { FrameAvailable?.Invoke(); }
        await RequestNextAsync(ct).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- continuous updates and fences

    /// <summary>
    /// After an update: with continuous updates the server pushes the next one itself; otherwise ask for it. The first
    /// update after the server confirmed continuous updates turns them on for the whole desktop (as the TigerVNC viewer does).
    /// </summary>
    private async Task RequestNextAsync(CancellationToken ct)
    {
        await _updateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_visible || _continuous) { return; }
            if (_continuousSupported && _options.ContinuousUpdates)
            {
                await SetContinuousAsync(true, ct).ConfigureAwait(false);
                return;
            }
            await RequestUpdateAsync(incremental: true, ct).ConfigureAwait(false);
        }
        finally { _ = _updateGate.Release(); }
    }

    /// <summary>EnableContinuousUpdates (150): on/off flag, then the area (always the whole desktop here).</summary>
    private async Task SetContinuousAsync(bool enable, CancellationToken ct)
    {
        byte[] message = ArrayPool<byte>.Shared.Rent(10);
        {
            var writer = new RfbWriter(message.AsSpan(0, 10));
            writer.U8(150);
            writer.U8(enable ? 1 : 0);
            writer.U16(0);
            writer.U16(0);
            writer.U16(_framebuffer.Width);
            writer.U16(_framebuffer.Height);
        }
        await SendPooledAsync(message, 10, ct).ConfigureAwait(false);
        bool first = enable && !_continuousEverOn;
        _continuous = enable;
        _continuousEverOn |= enable;
        if (enable) { _requestOutstanding = false; }
        if (first) { _options.Log?.Invoke($"VNC {_options.Host}:{_options.Port}: continuous updates on."); }
    }

    /// <summary>The desktop changed size: continuous updates cover the old area until told the new one.</summary>
    private async Task FollowResizeAsync(CancellationToken ct)
    {
        await _updateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_continuous) { await SetContinuousAsync(true, ct).ConfigureAwait(false); }
        }
        finally { _ = _updateGate.Release(); }
    }

    /// <summary>
    /// EndOfContinuousUpdates (150, no payload). The first one answers SetEncodings and says the server has the
    /// extension (TigerVNC only offers it to a client that also takes fences). Later ones confirm a disable — or, if
    /// the server ended continuous updates on its own, fall back to requesting updates.
    /// </summary>
    private async Task EndOfContinuousUpdatesAsync(CancellationToken ct)
    {
        await _updateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _continuousSupported = true;
            if (_continuous)
            {
                _continuous = false;
                if (_visible && !_requestOutstanding) { await RequestUpdateAsync(incremental: true, ct).ConfigureAwait(false); }
            }
        }
        finally { _ = _updateGate.Release(); }
    }

    /// <summary>
    /// ServerFence (248): 3 padding bytes, u32 flags, u8 length, payload (at most 64 bytes). A request is answered at
    /// once with the same payload; messages are handled strictly in order, so BlockBefore / BlockAfter hold by
    /// construction and are kept, SyncNext and Request are cleared (as the TigerVNC viewer answers). TigerVNC's server
    /// measures its round trips with these to pace continuous updates.
    /// </summary>
    private async Task ServerFenceAsync(CancellationToken ct)
    {
        await _reader.SkipAsync(3, ct).ConfigureAwait(false);
        uint flags = await _reader.U32Async(ct).ConfigureAwait(false);
        int length = await _reader.U8Async(ct).ConfigureAwait(false);
        if ((flags & FenceRequest) == 0 || length > 64)
        {
            await _reader.SkipAsync(length, ct).ConfigureAwait(false);   // an answer to us (we send none), or malformed
            return;
        }

        uint answer = flags & (FenceBlockBefore | FenceBlockAfter);
        byte[] message = ArrayPool<byte>.Shared.Rent(9 + length);
        try
        {
            {
                var writer = new RfbWriter(message.AsSpan(0, 9));
                writer.U8(248);
                writer.Zeros(3);
                writer.U32(answer);
                writer.U8(length);
            }
            await _reader.ReadAsync(message.AsMemory(9, length), ct).ConfigureAwait(false);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(message);
            throw;
        }

        await SendPooledAsync(message, 9 + length, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ExtendedDesktopSize: x is the reason (0 server, 1 this client's request, 2 another client), y the status
    /// (0 success). The first one answers our SetEncodings and says the server takes SetDesktopSize.
    /// </summary>
    private async Task ExtendedDesktopSizeAsync(int reason, int status, int width, int height, CancellationToken ct)
    {
        int screens = await _reader.U8Async(ct).ConfigureAwait(false);
        await _reader.SkipAsync(3, ct).ConfigureAwait(false);
        for (int i = 0; i < screens; i++)
        {
            uint id = await _reader.U32Async(ct).ConfigureAwait(false);
            await _reader.SkipAsync(8, ct).ConfigureAwait(false);
            uint flags = await _reader.U32Async(ct).ConfigureAwait(false);
            if (i == 0) { (_screenId, _screenFlags) = (id, flags); }
        }

        CanResize = true;
        if (status == 0)
        {
            _framebuffer.Resize(width, height);
            await FollowResizeAsync(ct).ConfigureAwait(false);
        }
        else if (reason == 1)
        {
            _options.Log?.Invoke($"VNC {_options.Host}:{_options.Port}: the server refused to resize the desktop (status {status}).");
        }
    }

    private async Task ServerCutTextAsync(CancellationToken ct)
    {
        await _reader.SkipAsync(3, ct).ConfigureAwait(false);
        int length = await _reader.S32Async(ct).ConfigureAwait(false);
        int size = length == int.MinValue ? int.MaxValue : Math.Abs(length);
        if (size > MaxCutText)
        {
            throw new VncProtocolException($"The server sent {size} bytes of clipboard data.");
        }

        byte[] data = ArrayPool<byte>.Shared.Rent(Math.Max(1, size));
        try
        {
            await _reader.ReadAsync(data.AsMemory(0, size), ct).ConfigureAwait(false);
            if (length >= 0)
            {
                ClipboardReceived?.Invoke(Encoding.Latin1.GetString(data, 0, size).ReplaceLineEndings());
                return;
            }

            (byte[]? first, byte[]? second, string? received) = _clipboard.Handle(data.AsMemory(0, size), ClipboardReceived is not null);
            if (first is not null) { await SendAsync(first, ct).ConfigureAwait(false); }
            if (second is not null) { await SendAsync(second, ct).ConfigureAwait(false); }
            if (received is not null) { ClipboardReceived?.Invoke(received); }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data);
        }
    }

    // ---------------------------------------------------------------- lifetime

    /// <summary>Ends the session from this side (e.g. input overflow) and reports it as a lost connection.</summary>
    public void Abort(string reason)
    {
        if (_disposed != 0 || !_connected) { return; }
        _abortReason = reason;
        _connected = false;
        try { _transport.Dispose(); } catch { /* already closed */ }
        _options.Log?.Invoke($"VNC {_options.Host}:{_options.Port}: {reason}");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) { return; }
        _connected = false;
        _clipboard.LocalText = null;
        _lifetime.Cancel();
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch { /* closing a broken stream */ }
        try { await _transport.DisposeAsync().ConfigureAwait(false); } catch { /* ditto */ }
        if (_receive is { } receive)
        {
            try { await receive.ConfigureAwait(false); } catch { /* reported through Disconnected */ }
        }
        _framebuffer.Clear();
        _decoder?.Dispose();
        _decoder = null;
        Files?.Close(null);
        if (_audio is { } audio) { await audio.DisposeAsync().ConfigureAwait(false); }
        _lifetime.Dispose();
    }

    /// <summary>Auto picked VeNCrypt, which turned out to offer nothing usable: retried without it.</summary>
    private sealed class VeNCryptUnusableException(string message) : Exception(message);
}
