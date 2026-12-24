namespace NestDeck.Terminal.Telnet;

/// <summary>
/// RFC 854 及其配套 RFC 的协议常量。数值逐条对照 RFC 原文确认,**不要凭记忆改动**。
/// </summary>
internal static class TelnetProtocol
{
    /// <summary>命令引导字节(Interpret As Command)。数据流里字面的 0xFF 必须双写。</summary>
    public const byte Iac = 255;

    /// <summary>子协商结束。</summary>
    public const byte Se = 240;

    /// <summary>子协商开始。</summary>
    public const byte Sb = 250;

    /// <summary>"我要启用"。</summary>
    public const byte Will = 251;

    /// <summary>"我不启用 / 我停用"。</summary>
    public const byte Wont = 252;

    /// <summary>"请你启用"。</summary>
    public const byte Do = 253;

    /// <summary>"请你别启用 / 请你停用"。</summary>
    public const byte Dont = 254;

    // ---- 选项码 ----

    /// <summary>RFC 856 BINARY:8 位透明传输(按方向分别协商)。</summary>
    public const byte OptionBinary = 0;

    /// <summary>RFC 857 ECHO:由对端回显。</summary>
    public const byte OptionEcho = 1;

    /// <summary>RFC 858 SUPPRESS-GO-AHEAD:抑制 GA,与 ECHO 同时生效才是逐字符模式。</summary>
    public const byte OptionSuppressGoAhead = 3;

    /// <summary>RFC 1091 TERMINAL-TYPE:上报 TERM。</summary>
    public const byte OptionTerminalType = 24;

    /// <summary>RFC 1073 NAWS:上报窗口行列。</summary>
    public const byte OptionNaws = 31;

    /// <summary>TERMINAL-TYPE 子协商:IS。</summary>
    public const byte TerminalTypeIs = 0;

    /// <summary>TERMINAL-TYPE 子协商:SEND。</summary>
    public const byte TerminalTypeSend = 1;
}
