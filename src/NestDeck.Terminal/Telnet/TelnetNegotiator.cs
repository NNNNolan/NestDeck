using System.Buffers;
using System.Text;
using NestDeck.Core.Hosts;

namespace NestDeck.Terminal.Telnet;

/// <summary>
/// Telnet 选项协商与 IAC 编解码的纯状态机(不碰套接字,因此可以逐字节单测)。
/// <para>
/// 三件事必须一处做全,漏一处的表现都是"平时都好,偶尔莫名其妙":
/// </para>
/// <list type="number">
///   <item><b>IAC 双写/还原覆盖所有字节路径</b> —— 出方向的字面 0xFF 发成 <c>IAC IAC</c>,
///     入方向还原。漏了它,输出里恰好出现 0xFF 时(二进制、UTF-8 尾字节、ZMODEM 帧)
///     后续字节会被当成命令吃掉。</item>
///   <item><b>子协商载荷里的 0xFF 同样要双写</b> —— NAWS 只在窗口宽或高恰为 255
///     (或 65280+)时才踩到,几乎必然被漏掉。</item>
///   <item><b>只在状态真的变化时回应</b> —— RFC 854 的要求。对已生效的选项再回一次
///     WILL/DO 就是协商回环,两端能一直对着刷。我们**主动请求**过的选项还要记成"待确认"
///     (RFC 1143 的 WANTYES):对端的 DO/WILL 是对我们请求的确认,不是新请求,不再回应;
///     对端的 DONT/WONT 是拒绝,同样不回应。</item>
/// </list>
/// <para>
/// 线程:读泵调 <see cref="Process" />,写侧调 <see cref="EncodeOutbound" /> 与
/// <see cref="BuildWindowSize" />,界面线程读几个状态属性 —— 选项表是 <see cref="HashSet{T}" />,
/// 读写并发不安全,所以全部入口共用一把锁(每次持有的时间是微秒级)。
/// </para>
/// </summary>
internal sealed class TelnetNegotiator
{
    // 6 字节的 TERMINAL-TYPE SEND 对 40 字节终端名最多回 6 + 2 * 40 = 86 字节。
    // 被切开的子协商可能在下一片首字节就完成，因此同时保留比例和跨片余量。
    private const int TerminalTypeSendFrameBytes = 6;
    internal const int MaximumTerminalTypeResponseBytes =
        TerminalTypeSendFrameBytes + 2 * HostProfileRules.MaxTelnetTerminalTypeLength;
    internal const int MaximumResponseBytesPerInputByte =
        (MaximumTerminalTypeResponseBytes + TerminalTypeSendFrameBytes - 1) /
        TerminalTypeSendFrameBytes;
    internal const int MaximumCarriedResponseBytes = MaximumTerminalTypeResponseBytes;
    private const int StackBufferSize = 512;
    private static readonly string DefaultTerminalType = new TelnetOptions().TerminalType;

    /// <summary>
    /// 一段子协商超过这么多字节仍没等到 <c>IAC SE</c>,就当它坏了、回到数据态。
    /// 不设这道闸,一台发了 <c>IAC SB</c> 却永远不发 <c>IAC SE</c> 的设备(固件 bug)
    /// 会让之后的全部输出都被当成子协商吞掉 —— 屏幕从此不动。
    /// 64KB 远大于任何正常的子协商(MUD 的 GMCP 之类 JSON 载荷也是 KB 级)。
    /// </summary>
    internal const int MaxSubnegotiation = 64 * 1024;

    /// <summary>入方向解析状态。</summary>
    private enum State
    {
        Data,
        Iac,
        Negotiate,
        SubnegotiationStart,
        Subnegotiation,
        SubnegotiationIac
    }

    private readonly Lock _gate = new();
    private readonly TelnetOptions _config;
    private readonly byte[] _terminalTypeAscii;

    // 本端(我们 WILL 了什么)与对端(我们 DO 了什么)的启用状态。
    private readonly HashSet<byte> _localEnabled = [];
    private readonly HashSet<byte> _remoteEnabled = [];

    // 我们主动发出、还没等到回音的请求(RFC 1143 的 WANTYES)。
    private readonly HashSet<byte> _localRequested = [];
    private readonly HashSet<byte> _remoteRequested = [];

    private byte _subnegotiationOption;
    private byte _subnegotiationSubcommand;
    private bool _hasSubnegotiationSubcommand;
    private int _subnegotiationLength;

    private State _state = State.Data;
    private byte _command;
    private bool _lastWasCarriageReturn;

    /// <summary>
    /// 上一次出方向写入以裸 CR 收尾,我们已经替它补了 LF / NUL。
    /// 下一次写入若正好以同一个字节开头(粘贴的 CRLF 恰好被切在两次写入之间),就吞掉它,
    /// 否则线上会是 <c>CR LF LF</c> —— 多出一个空行。
    /// </summary>
    private bool _outboundEndedWithCarriageReturn;

    /// <summary>当前窗口列数(NAWS 生效后每次变化都会重发)。</summary>
    private int _columns = 80;

    /// <summary>当前窗口行数。</summary>
    private int _rows = 24;

    /// <summary>
    /// Initializes a Telnet negotiator.
    /// </summary>
    /// <param name="config">协商策略(TERM、回车模式、是否要 BINARY)。</param>
    public TelnetNegotiator(TelnetOptions config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _terminalTypeAscii = Encoding.ASCII.GetBytes(ResolveTerminalTypeName(config));
    }

    internal static int GetResponseBufferSize(int inputLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inputLength);
        return checked(
            inputLength * MaximumResponseBytesPerInputByte +
            MaximumCarriedResponseBytes);
    }

    /// <summary>对端是否已启用 ECHO(它负责回显我们的输入)。</summary>
    public bool RemoteEcho => IsEnabled(_remoteEnabled, TelnetProtocol.OptionEcho);

    /// <summary>对端是否已启用 SUPPRESS-GO-AHEAD。</summary>
    public bool RemoteSuppressGoAhead => IsEnabled(_remoteEnabled, TelnetProtocol.OptionSuppressGoAhead);

    /// <summary>出方向是否已进入 BINARY(8 位透明:不再改写回车)。</summary>
    public bool BinaryOutbound => IsEnabled(_localEnabled, TelnetProtocol.OptionBinary);

    /// <summary>入方向是否已进入 BINARY(不再做 CR NUL → CR 归一)。</summary>
    public bool BinaryInbound => IsEnabled(_remoteEnabled, TelnetProtocol.OptionBinary);

    /// <summary>NAWS 是否已启用(对端 DO 过)。</summary>
    public bool NawsEnabled => IsEnabled(_localEnabled, TelnetProtocol.OptionNaws);

    /// <summary>
    /// 连接建立后主动发出的第一批协商。
    /// <para>
    /// 只发**我们真正想要**的四项(+ 可选 BINARY):TERMINAL-TYPE 与 NAWS 由我们提供,
    /// ECHO 与 SGA 要对端提供 —— RFC 858 明确这两项同时生效才是"逐字符回显",
    /// 也就是 vim/htop 能工作的前提。每一项都记成"待确认",对端的应答据此识别为确认而非新请求。
    /// </para>
    /// </summary>
    /// <param name="columns">初始列数。</param>
    /// <param name="rows">初始行数。</param>
    /// <returns>要发给对端的字节。</returns>
    public byte[] BuildInitialRequests(int columns, int rows)
    {
        Span<byte> buffer = stackalloc byte[32];
        int length = BuildInitialRequests(columns, rows, buffer);
        return buffer[..length].ToArray();
    }

    /// <summary>
    /// 将首批协商写入调用方缓冲，返回写入长度。
    /// </summary>
    public int BuildInitialRequests(int columns, int rows, Span<byte> destination)
    {
        int required = _config.RequestBinary ? 21 : 15;
        if (destination.Length < required)
        {
            throw new ArgumentException(
                "The Telnet negotiation buffer is too small.",
                nameof(destination));
        }

        lock (_gate)
        {
            _columns = Normalize(columns, 80);
            _rows = Normalize(rows, 24);
            var output = new ByteWriter(destination);
            RequestLocal(ref output, TelnetProtocol.OptionTerminalType);
            RequestLocal(ref output, TelnetProtocol.OptionNaws);
            RequestLocal(ref output, TelnetProtocol.OptionSuppressGoAhead);
            RequestRemote(ref output, TelnetProtocol.OptionSuppressGoAhead);
            RequestRemote(ref output, TelnetProtocol.OptionEcho);
            if (_config.RequestBinary)
            {
                // 按方向分别协商:我们要发 8 位透明(WILL),也要能收 8 位透明(DO)。
                RequestLocal(ref output, TelnetProtocol.OptionBinary);
                RequestRemote(ref output, TelnetProtocol.OptionBinary);
            }
            return output.Length;
        }
    }

    /// <summary>
    /// 处理一段收到的原始字节:命令与子协商就地消化(应答写进 <paramref name="responses" />),
    /// 剩下的净数据写进 <paramref name="data" /> 交给终端引擎。
    /// </summary>
    /// <param name="input">收到的原始字节。</param>
    /// <param name="data">输出:去掉协议字节后的净数据。</param>
    /// <param name="responses">输出:要回给对端的协商字节。</param>
    public void Process(ReadOnlySpan<byte> input, List<byte> data, List<byte> responses)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(responses);
        if (input.IsEmpty)
        {
            return;
        }

        int dataCapacity = input.Length;
        int responseCapacity = GetResponseBufferSize(input.Length);
        byte[]? rentedData = null;
        byte[]? rentedResponses = null;
        Span<byte> dataBuffer = stackalloc byte[StackBufferSize];
        Span<byte> responseBuffer = stackalloc byte[StackBufferSize];
        if (dataCapacity > StackBufferSize)
        {
            rentedData = ArrayPool<byte>.Shared.Rent(dataCapacity);
            dataBuffer = rentedData;
        }
        if (responseCapacity > StackBufferSize)
        {
            rentedResponses = ArrayPool<byte>.Shared.Rent(responseCapacity);
            responseBuffer = rentedResponses;
        }

        try
        {
            Process(
                input,
                dataBuffer,
                responseBuffer,
                out int dataLength,
                out int responseLength);
            for (int index = 0; index < dataLength; index++)
            {
                data.Add(dataBuffer[index]);
            }
            for (int index = 0; index < responseLength; index++)
            {
                responses.Add(responseBuffer[index]);
            }
        }
        finally
        {
            if (rentedData is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedData);
            }
            if (rentedResponses is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedResponses);
            }
        }
    }

    /// <summary>
    /// 将收到的原始字节解析进调用方缓冲，避免每次读取创建 List 与拷贝数组。
    /// </summary>
    public void Process(
        ReadOnlySpan<byte> input,
        Span<byte> data,
        Span<byte> responses,
        out int dataLength,
        out int responseLength)
    {
        if (input.IsEmpty)
        {
            dataLength = 0;
            responseLength = 0;
            return;
        }
        if (data.Length < input.Length)
        {
            throw new ArgumentException(
                "The Telnet data buffer is smaller than the input.",
                nameof(data));
        }
        if (responses.Length < GetResponseBufferSize(input.Length))
        {
            throw new ArgumentException(
                "The Telnet response buffer is too small for the input.",
                nameof(responses));
        }

        lock (_gate)
        {
            var dataWriter = new ByteWriter(data);
            var responseWriter = new ByteWriter(responses);
            foreach (byte current in input)
            {
                Step(current, ref dataWriter, ref responseWriter);
            }
            dataLength = dataWriter.Length;
            responseLength = responseWriter.Length;
        }
    }

    private void Step(byte current, ref ByteWriter data, ref ByteWriter responses)
    {
        switch (_state)
        {
            case State.Data:
                if (current == TelnetProtocol.Iac)
                {
                    _state = State.Iac;
                    break;
                }
                Emit(ref data, current);
                break;

            case State.Iac:
                if (current == TelnetProtocol.Iac)
                {
                    // IAC IAC = 一个字面的 0xFF。
                    _state = State.Data;
                    Emit(ref data, TelnetProtocol.Iac);
                    break;
                }
                if (current is TelnetProtocol.Will or TelnetProtocol.Wont
                    or TelnetProtocol.Do or TelnetProtocol.Dont)
                {
                    _command = current;
                    _state = State.Negotiate;
                    break;
                }
                if (current == TelnetProtocol.Sb)
                {
                    _state = State.SubnegotiationStart;
                    break;
                }
                // 其余单字节命令(GA / NOP / DM…)对全屏终端没有意义,吃掉即可。
                _state = State.Data;
                break;

            case State.Negotiate:
                Negotiate(_command, current, ref responses);
                _state = State.Data;
                break;

            case State.SubnegotiationStart:
                _subnegotiationOption = current;
                _hasSubnegotiationSubcommand = false;
                _subnegotiationLength = 1;
                _state = State.Subnegotiation;
                break;

            case State.Subnegotiation:
                if (current == TelnetProtocol.Iac)
                {
                    _state = State.SubnegotiationIac;
                    break;
                }
                AppendSubnegotiation(current, ref data);
                break;

            case State.SubnegotiationIac:
                if (current == TelnetProtocol.Iac)
                {
                    // 载荷里的字面 0xFF(对端按规范双写过)。
                    _state = State.Subnegotiation;
                    AppendSubnegotiation(TelnetProtocol.Iac, ref data);
                    break;
                }
                if (current == TelnetProtocol.Se)
                {
                    HandleSubnegotiation(ref responses);
                    _subnegotiationLength = 0;
                    _state = State.Data;
                    break;
                }
                // 规范外的写法:当作子协商被打断,回到数据态重新同步。
                _subnegotiationLength = 0;
                _state = State.Data;
                break;
        }
    }

    /// <summary>
    /// 收一个子协商载荷字节。只保留选项码和第一个子命令字节,其余载荷不保存(内存有界),
    /// 超过 <see cref="MaxSubnegotiation" /> 还没结束就放弃这段子协商,当前字节起按数据处理。
    /// </summary>
    private void AppendSubnegotiation(byte value, ref ByteWriter data)
    {
        if (++_subnegotiationLength > MaxSubnegotiation)
        {
            _subnegotiationLength = 0;
            _state = State.Data;
            Emit(ref data, value);
            return;
        }
        if (!_hasSubnegotiationSubcommand)
        {
            _subnegotiationSubcommand = value;
            _hasSubnegotiationSubcommand = true;
        }
    }

    /// <summary>
    /// 把要发给对端的用户数据编码成线上字节:0xFF 双写,并按需改写回车。
    /// <para>
    /// **BINARY 生效后一律不改写**。这是刻意的:CR 改写只对"用户敲的回车"成立,
    /// 而这个方法看到的还有粘贴内容与 ZMODEM 帧 —— 对整条出方向流改写会把它们打坏。
    /// BINARY 谈成时按 8 位透明原样发;没谈成才退回 NVT 的 CR 规则(那种对端本来也跑不了 ZMODEM)。
    /// </para>
    /// <para>
    /// 调用方必须串行调用(会话在写锁里调):跨调用记着"上一次是否以裸 CR 收尾"。
    /// </para>
    /// </summary>
    /// <param name="data">用户数据。</param>
    /// <returns>线上字节。</returns>
    public byte[] EncodeOutbound(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return [];
        }

        int maximum = checked(data.Length * 2);
        byte[]? rented = null;
        Span<byte> destination = stackalloc byte[StackBufferSize];
        if (maximum > StackBufferSize)
        {
            rented = ArrayPool<byte>.Shared.Rent(maximum);
            destination = rented;
        }

        try
        {
            int length = EncodeOutbound(data, destination);
            return destination[..length].ToArray();
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// 将用户数据编码进调用方缓冲，返回写入长度。
    /// </summary>
    public int EncodeOutbound(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        if (data.Length > destination.Length / 2)
        {
            throw new ArgumentException(
                "The Telnet outbound buffer must hold at least twice the input length.",
                nameof(destination));
        }

        lock (_gate)
        {
            var output = new ByteWriter(destination);
            bool rewriteCarriageReturn = !_localEnabled.Contains(TelnetProtocol.OptionBinary)
                                         && _config.EnterMode != TelnetEnterMode.Cr;
            byte filler = _config.EnterMode == TelnetEnterMode.CrLf ? (byte)0x0A : (byte)0x00;
            int start = 0;
            if (_outboundEndedWithCarriageReturn)
            {
                _outboundEndedWithCarriageReturn = false;
                // 上一次已经替那个 CR 补过 filler:本次若正以它开头,就是同一个换行的后半截。
                if (rewriteCarriageReturn && data.Length > 0 && data[0] == filler)
                {
                    start = 1;
                }
            }
            for (int index = start; index < data.Length; index++)
            {
                byte current = data[index];
                if (current == TelnetProtocol.Iac)
                {
                    output.Add(TelnetProtocol.Iac);
                    output.Add(TelnetProtocol.Iac);
                    continue;
                }
                output.Add(current);
                if (!rewriteCarriageReturn || current != 0x0D)
                {
                    continue;
                }
                // 已经是 CR LF 就别再补:补了会变成两行。
                if (index + 1 < data.Length && data[index + 1] is 0x0A or 0x00)
                {
                    continue;
                }
                output.Add(filler);
                _outboundEndedWithCarriageReturn = index == data.Length - 1;
            }
            return output.Length;
        }
    }

    /// <summary>
    /// 构造 NAWS 子协商帧;NAWS 未启用或尺寸没变时返回 <see langword="null" />。
    /// 载荷里等于 0xFF 的字节按 RFC 1073 双写(宽或高恰为 255 时才会遇到)。
    /// </summary>
    /// <param name="columns">列数。</param>
    /// <param name="rows">行数。</param>
    /// <returns>要发送的字节;无需发送时为 null。</returns>
    public byte[]? BuildWindowSize(int columns, int rows)
    {
        Span<byte> frame = stackalloc byte[16];
        int length = BuildWindowSize(columns, rows, frame);
        return length == 0 ? null : frame[..length].ToArray();
    }

    /// <summary>
    /// 将 NAWS 帧写入调用方缓冲，无需发送时返回 0。
    /// </summary>
    public int BuildWindowSize(int columns, int rows, Span<byte> destination)
    {
        lock (_gate)
        {
            int normalizedColumns = Normalize(columns, _columns);
            int normalizedRows = Normalize(rows, _rows);
            bool unchanged = normalizedColumns == _columns && normalizedRows == _rows;
            if (!_localEnabled.Contains(TelnetProtocol.OptionNaws) || unchanged)
            {
                _columns = normalizedColumns;
                _rows = normalizedRows;
                return 0;
            }

            int required = 9 +
                           (NeedsEscape(normalizedColumns >> 8) ? 1 : 0) +
                           (NeedsEscape(normalizedColumns & 0xFF) ? 1 : 0) +
                           (NeedsEscape(normalizedRows >> 8) ? 1 : 0) +
                           (NeedsEscape(normalizedRows & 0xFF) ? 1 : 0);
            if (destination.Length < required)
            {
                throw new ArgumentException(
                    "The Telnet window size buffer is too small.",
                    nameof(destination));
            }

            _columns = normalizedColumns;
            _rows = normalizedRows;
            var output = new ByteWriter(destination);
            AppendWindowSizeFrame(ref output, normalizedColumns, normalizedRows);
            return output.Length;
        }
    }

    private static void AppendWindowSizeFrame(
        ref ByteWriter output,
        int columns,
        int rows)
    {
        output.Add(TelnetProtocol.Iac);
        output.Add(TelnetProtocol.Sb);
        output.Add(TelnetProtocol.OptionNaws);
        AppendEscaped(ref output, (byte)(columns >> 8));
        AppendEscaped(ref output, (byte)(columns & 0xFF));
        AppendEscaped(ref output, (byte)(rows >> 8));
        AppendEscaped(ref output, (byte)(rows & 0xFF));
        output.Add(TelnetProtocol.Iac);
        output.Add(TelnetProtocol.Se);
    }

    private void Negotiate(byte command, byte option, ref ByteWriter responses)
    {
        switch (command)
        {
            // 对端说"我要启用 x":我们想要就 DO,不想要就 DONT。
            case TelnetProtocol.Will:
                if (WantRemote(option))
                {
                    bool requested = _remoteRequested.Remove(option);
                    // 状态变了才回;是对我们 DO 的确认时也不回(RFC 1143),否则两端对刷。
                    if (_remoteEnabled.Add(option) && !requested)
                    {
                        Command(ref responses, TelnetProtocol.Do, option);
                    }
                    break;
                }
                Command(ref responses, TelnetProtocol.Dont, option);
                break;

            // 对端说"我不启用 x":拒绝我们的请求时不回,撤销已生效的选项时回 DONT。
            case TelnetProtocol.Wont:
                if (_remoteRequested.Remove(option))
                {
                    _ = _remoteEnabled.Remove(option);
                    break;
                }
                if (_remoteEnabled.Remove(option))
                {
                    Command(ref responses, TelnetProtocol.Dont, option);
                }
                break;

            // 对端说"请你启用 x":我们能做就 WILL。
            case TelnetProtocol.Do:
                if (WantLocal(option))
                {
                    bool requested = _localRequested.Remove(option);
                    if (!_localEnabled.Add(option))
                    {
                        break;
                    }
                    if (!requested)
                    {
                        Command(ref responses, TelnetProtocol.Will, option);
                    }
                    if (option == TelnetProtocol.OptionNaws)
                    {
                        // NAWS 一旦启用必须立刻上报一次当前尺寸,否则对端一直按 80x24 画,
                        // 直到用户碰巧拉一下窗口才对上(htop/vim 在此之前全是错位的)。
                        AppendWindowSizeFrame(ref responses, _columns, _rows);
                    }
                    break;
                }
                Command(ref responses, TelnetProtocol.Wont, option);
                break;

            // 对端说"请你别启用 x"。
            case TelnetProtocol.Dont:
                if (_localRequested.Remove(option))
                {
                    _ = _localEnabled.Remove(option);
                    break;
                }
                if (_localEnabled.Remove(option))
                {
                    Command(ref responses, TelnetProtocol.Wont, option);
                }
                break;
        }
    }

    private void HandleSubnegotiation(ref ByteWriter responses)
    {
        if (_subnegotiationLength < 2
            || !_hasSubnegotiationSubcommand
            || _subnegotiationOption != TelnetProtocol.OptionTerminalType
            || _subnegotiationSubcommand != TelnetProtocol.TerminalTypeSend)
        {
            return;
        }
        // IAC SB 24 IS <term> IAC SE。对端可能反复 SEND 以枚举我们支持的类型;
        // 我们只有一个,按惯例每次都回同一个(枚举方看到重复即停止)。
        responses.Add(TelnetProtocol.Iac);
        responses.Add(TelnetProtocol.Sb);
        responses.Add(TelnetProtocol.OptionTerminalType);
        responses.Add(TelnetProtocol.TerminalTypeIs);
        foreach (byte value in _terminalTypeAscii)
        {
            AppendEscaped(ref responses, value);
        }
        responses.Add(TelnetProtocol.Iac);
        responses.Add(TelnetProtocol.Se);
    }

    // Older profiles allowed longer names. Keep their existing on-wire value when connecting.
    private static string ResolveTerminalTypeName(TelnetOptions config)
    {
        string name = string.IsNullOrWhiteSpace(config.TerminalType)
            ? DefaultTerminalType
            : config.TerminalType.Trim();
        return name.Length > HostProfileRules.MaxTelnetTerminalTypeLength
            ? name[..HostProfileRules.MaxTelnetTerminalTypeLength]
            : name;
    }

    /// <summary>我们希望对端启用的选项。其余一律 DONT —— 不认识的选项开着只会带来意外。</summary>
    private bool WantRemote(byte option) => option switch
    {
        TelnetProtocol.OptionEcho => true,
        TelnetProtocol.OptionSuppressGoAhead => true,
        TelnetProtocol.OptionBinary => _config.RequestBinary,
        _ => false
    };

    /// <summary>我们自己能提供的选项。</summary>
    private bool WantLocal(byte option) => option switch
    {
        TelnetProtocol.OptionTerminalType => true,
        TelnetProtocol.OptionNaws => true,
        TelnetProtocol.OptionSuppressGoAhead => true,
        TelnetProtocol.OptionBinary => _config.RequestBinary,
        // ECHO 由对端做。我们回显自己的输入是"本地回显",那是显示层的事,
        // 不该让对端以为我们会把它的输出再回给它。
        _ => false
    };

    /// <summary>
    /// 写一个净数据字节。非 BINARY 入方向时按 RFC 854 把 <c>CR NUL</c> 归一成裸 CR:
    /// NUL 喂进 VT 引擎虽然无害,但会污染回滚缓冲与"导出缓冲区"的结果。
    /// </summary>
    private void Emit(ref ByteWriter data, byte value)
    {
        if (!_remoteEnabled.Contains(TelnetProtocol.OptionBinary) && _lastWasCarriageReturn && value == 0x00)
        {
            _lastWasCarriageReturn = false;
            return;
        }
        _lastWasCarriageReturn = value == 0x0D;
        data.Add(value);
    }

    private bool IsEnabled(HashSet<byte> options, byte option)
    {
        lock (_gate)
        {
            return options.Contains(option);
        }
    }

    private void RequestLocal(ref ByteWriter output, byte option)
    {
        if (!_localEnabled.Contains(option) && _localRequested.Add(option))
        {
            Command(ref output, TelnetProtocol.Will, option);
        }
    }

    private void RequestRemote(ref ByteWriter output, byte option)
    {
        if (!_remoteEnabled.Contains(option) && _remoteRequested.Add(option))
        {
            Command(ref output, TelnetProtocol.Do, option);
        }
    }

    private static void AppendEscaped(ref ByteWriter output, byte value)
    {
        output.Add(value);
        if (value == TelnetProtocol.Iac)
        {
            output.Add(TelnetProtocol.Iac);
        }
    }

    private static void Command(ref ByteWriter output, byte command, byte option)
    {
        output.Add(TelnetProtocol.Iac);
        output.Add(command);
        output.Add(option);
    }

    /// <summary>行列钳到 1–65535(NAWS 是两个 16 位值);非法值退回上一次的有效值。</summary>
    private static int Normalize(int value, int fallback) => value is > 0 and <= 65535 ? value : fallback;

    private static bool NeedsEscape(int value) => (byte)value == TelnetProtocol.Iac;

    private ref struct ByteWriter
    {
        private readonly Span<byte> _destination;

        public ByteWriter(Span<byte> destination)
        {
            _destination = destination;
        }

        public int Length { get; private set; }

        public void Add(byte value)
        {
            if ((uint)Length >= (uint)_destination.Length)
            {
                throw new InvalidOperationException("Telnet encoding buffer is too small.");
            }
            _destination[Length++] = value;
        }
    }
}
