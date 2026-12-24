using System.Text;
using NestDeck.Protocols.Rdp;

namespace NestDeck.Rdp;

public sealed record RdpDriveSharing(bool AllWindowsDrives, IReadOnlyList<string> Folders);

/// <summary>
/// Describes a required RDP gateway route.
/// </summary>
public sealed class RdpGateway
{
    /// <summary>
    /// Creates a required gateway route.
    /// </summary>
    public RdpGateway(string host, int port, string username, string domain = "")
    {
        Host = RdpTextRules.ValidateRequired(host, RdpTextRules.MaxHostBytes, nameof(host));
        Port = RdpPlanRules.ValidatePort(port, nameof(port));
        Username = RdpTextRules.ValidateRequired(
            username,
            RdpTextRules.MaxMetadataBytes,
            nameof(username));
        Domain = RdpTextRules.Validate(domain, RdpTextRules.MaxMetadataBytes, nameof(domain));
    }

    /// <summary>
    /// Gets the gateway host.
    /// </summary>
    public string Host { get; }

    /// <summary>
    /// Gets the gateway port.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// Gets the independent gateway account name.
    /// </summary>
    public string Username { get; }

    /// <summary>
    /// Gets the optional gateway domain.
    /// </summary>
    public string Domain { get; }
}

/// <summary>
/// Describes a validated, secret-free RDP connection.
/// </summary>
public sealed class RdpConnectionPlan
{
    /// <summary>
    /// The desktop width used when no explicit size is supplied.
    /// </summary>
    public const int DefaultDesktopWidth = 1280;

    /// <summary>
    /// The desktop height used when no explicit size is supplied.
    /// </summary>
    public const int DefaultDesktopHeight = 720;

    /// <summary>Maximum pixel area requested by the UI for a desktop frame.</summary>
    public const int MaximumDesktopPixels = 7680 * 4320;

    /// <summary>
    /// Creates a connection plan. Supplying a gateway makes that gateway mandatory.
    /// </summary>
    public RdpConnectionPlan(
        string host,
        int port,
        string username,
        string domain = "",
        int? desktopWidth = null,
        int? desktopHeight = null,
        RdpGateway? gateway = null)
    {
        Host = RdpTextRules.ValidateRequired(host, RdpTextRules.MaxHostBytes, nameof(host));
        Port = RdpPlanRules.ValidatePort(port, nameof(port));
        Username = RdpTextRules.ValidateRequired(
            username,
            RdpTextRules.MaxMetadataBytes,
            nameof(username));
        Domain = RdpTextRules.Validate(domain, RdpTextRules.MaxMetadataBytes, nameof(domain));

        if (desktopWidth.HasValue != desktopHeight.HasValue)
        {
            throw new ArgumentException("Desktop width and height must be provided together.");
        }

        DesktopWidth = desktopWidth ?? DefaultDesktopWidth;
        DesktopHeight = desktopHeight ?? DefaultDesktopHeight;
        RdpPlanRules.ValidateDesktopSize(DesktopWidth, DesktopHeight);
        Gateway = gateway;
    }

    /// <summary>
    /// Gets the desktop host.
    /// </summary>
    public string Host { get; }

    /// <summary>
    /// Gets the desktop port.
    /// </summary>
    public int Port { get; }

    /// <summary>
    /// Gets the desktop account name.
    /// </summary>
    public string Username { get; }

    /// <summary>
    /// Gets the optional desktop domain.
    /// </summary>
    public string Domain { get; }

    /// <summary>
    /// Gets the requested desktop width.
    /// </summary>
    public int DesktopWidth { get; }

    /// <summary>
    /// Gets the requested desktop height.
    /// </summary>
    public int DesktopHeight { get; }

    /// <summary>
    /// Gets the required gateway route, or <see langword="null"/> for a direct connection.
    /// </summary>
    public RdpGateway? Gateway { get; }

    public RdpDriveSharing? DriveSharing { get; init; }
}

internal static class RdpTextRules
{
    internal const int MaxHostBytes = 4096;
    internal const int MaxMetadataBytes = 32768;
    internal const int MaxSecretBytes = 32768;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static string Validate(string? value, int maxBytes, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Contains('\0'))
        {
            throw new ArgumentException("Text cannot contain a NUL character.", parameterName);
        }

        int byteCount;
        try
        {
            byteCount = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("Text is not valid UTF-16.", parameterName, exception);
        }

        if (byteCount > maxBytes)
        {
            throw new ArgumentException($"UTF-8 text exceeds {maxBytes} bytes.", parameterName);
        }

        return value;
    }

    internal static string ValidateRequired(string? value, int maxBytes, string parameterName)
    {
        var normalized = Validate(value, maxBytes, parameterName);
        if (normalized.Length == 0)
        {
            throw new ArgumentException("Text is required.", parameterName);
        }

        return normalized;
    }

    internal static int GetByteCount(string value)
    {
        return StrictUtf8.GetByteCount(value);
    }

    internal static void Encode(string value, Span<byte> destination)
    {
        StrictUtf8.GetBytes(value, destination);
    }

    internal static void ValidateSecret(ReadOnlySpan<byte> value, string parameterName)
    {
        if (value.Length > MaxSecretBytes)
        {
            throw new ArgumentException(
                $"UTF-8 credential exceeds {MaxSecretBytes} bytes.",
                parameterName);
        }

        try
        {
            StrictUtf8.GetCharCount(value);
        }
        catch (DecoderFallbackException)
        {
            throw new ArgumentException(
                "Credential bytes are not valid UTF-8.",
                parameterName);
        }

        if (value.Contains((byte)0))
        {
            throw new ArgumentException(
                "Credential bytes cannot contain NUL.",
                parameterName);
        }
    }
}

internal static class RdpPlanRules
{
    internal static int ValidatePort(int port, string parameterName)
    {
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(parameterName, port, "Port must be between 1 and 65535.");
        }

        return port;
    }

    internal static void ValidateDesktopSize(int width, int height)
    {
        if (width is < 1 or > 8192)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                width,
                "Desktop width must be between 1 and 8192.");
        }

        if (height is < 1 or > 8192)
        {
            throw new ArgumentOutOfRangeException(
                nameof(height),
                height,
                "Desktop height must be between 1 and 8192.");
        }

    }
}
