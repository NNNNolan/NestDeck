namespace NestDeck.Rdp;

/// <summary>
/// Identifies the current managed RDP session state.
/// </summary>
public enum RdpSessionState
{
    Created = 1,
    Connecting = 2,
    Connected = 3,
    Disconnecting = 4,
    Disconnected = 5,
    Failed = 6,
    Cancelled = 7
}

/// <summary>
/// Identifies why a session was cancelled.
/// </summary>
public enum RdpCancelReason
{
    None = 0,
    User = 1,
    Timeout = 2,
    Shutdown = 3
}

/// <summary>
/// Describes the result of a frame or input operation.
/// </summary>
public enum RdpOperationStatus
{
    Ok = 0,
    InvalidArgument = 1,
    BufferTooSmall = 2,
    NotStarted = 3,
    NotConnected = 4,
    QueueFull = 5,
    InvalidState = 6,
    Cancelled = 7,
    Disposed = 8,
    StaleFrame = 9,
    NativeFailure = 10
}

/// <summary>
/// Identifies the current native clipboard channel state.
/// </summary>
public enum RdpClipboardState
{
    Unavailable = 0,
    Ready = 1,
    Disconnected = 2
}

/// <summary>
/// Describes a clipboard publication or file-transfer result.
/// </summary>
public enum RdpClipboardStatus
{
    Ok = 0,
    Unavailable = 1,
    FormatUnavailable = 2,
    RemoteRejected = 3,
    StaleGeneration = 4,
    FileTooLarge = 5,
    RequestLimit = 6,
    Cancelled = 7,
    Busy = 8,
    NativeFailure = 9
}

/// <summary>
/// The result of publishing local clipboard content.
/// </summary>
public readonly record struct RdpClipboardPublicationResult(
    ulong Revision,
    RdpClipboardStatus Status)
{
    public bool IsSuccess => Status == RdpClipboardStatus.Ok;
}

/// <summary>
/// A copied text value from the remote clipboard.
/// </summary>
public sealed record RdpClipboardText(ulong Generation, string Text);

/// <summary>
/// A validated remote clipboard file descriptor.
/// </summary>
public sealed record RdpClipboardFile(
    uint ListIndex,
    string RelativePath,
    bool IsDirectory,
    bool IsSizeKnown,
    ulong Size);

/// <summary>
/// A copied remote clipboard file list.
/// </summary>
public sealed record RdpClipboardFileList(
    ulong Generation,
    IReadOnlyList<RdpClipboardFile> Files);

/// <summary>
/// Controls how an existing destination file is handled during remote clipboard save.
/// </summary>
public enum RdpClipboardConflictPolicy
{
    Fail = 0,
    Rename = 1,
    Skip = 2,
    Replace = 3
}

/// <summary>
/// Identifies the aggregate state of a remote clipboard save.
/// </summary>
public enum RdpClipboardSaveState
{
    Completed = 1,
    Partial = 2,
    Canceled = 3,
    Failed = 4
}

/// <summary>
/// Identifies the outcome of one remote clipboard entry.
/// </summary>
public enum RdpClipboardSaveItemState
{
    Saved = 1,
    Skipped = 2,
    Failed = 3,
    Canceled = 4
}

/// <summary>
/// Describes why a remote clipboard save stopped or rejected an entry.
/// </summary>
public enum RdpClipboardSaveFailure
{
    None = 0,
    Unavailable = 1,
    FormatUnavailable = 2,
    RemoteRejected = 3,
    StaleGeneration = 4,
    FileTooLarge = 5,
    RequestLimit = 6,
    Canceled = 7,
    Busy = 8,
    Timeout = 9,
    InvalidPath = 10,
    Conflict = 11,
    Io = 12,
    NativeFailure = 13
}

/// <summary>
/// Limits and conflict handling for a remote clipboard save.
/// </summary>
public sealed record RdpClipboardSaveOptions
{
    public RdpClipboardConflictPolicy ConflictPolicy { get; init; } =
        RdpClipboardConflictPolicy.Fail;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Reports aggregate progress for a remote clipboard save.
/// </summary>
public sealed record RdpClipboardSaveProgress(
    int CompletedItems,
    int TotalItems,
    ulong BytesSaved,
    ulong? TotalBytes,
    string? RelativePath);

/// <summary>
/// The final outcome of one remote clipboard entry.
/// </summary>
public sealed record RdpClipboardSaveItemResult(
    uint ListIndex,
    string RelativePath,
    bool IsDirectory,
    ulong Size,
    RdpClipboardSaveItemState State,
    RdpClipboardSaveFailure Failure,
    string? DestinationPath);

/// <summary>
/// The aggregate result of a remote clipboard save.
/// </summary>
public sealed record RdpClipboardSaveResult(
    ulong Generation,
    RdpClipboardSaveState State,
    RdpClipboardSaveFailure Failure,
    IReadOnlyList<RdpClipboardSaveItemResult> Items)
{
    public bool IsSuccess => State == RdpClipboardSaveState.Completed;
}

/// <summary>
/// Identifies a native RDP input event type.
/// </summary>
public enum RdpInputType
{
    Keyboard = 1,
    Unicode = 2,
    Mouse = 3,
    ExtendedMouse = 4,
    FocusIn = 5,
    Synchronize = 6
}

/// <summary>
/// FreeRDP keyboard event flags.
/// </summary>
[Flags]
public enum RdpKeyboardFlags : ushort
{
    None = 0,
    Extended = 0x0100,
    Extended1 = 0x0200,
    Down = 0x4000,
    Release = 0x8000
}

/// <summary>
/// FreeRDP pointer event flags.
/// </summary>
[Flags]
public enum RdpMouseFlags : ushort
{
    None = 0,
    WheelNegative = 0x0100,
    Wheel = 0x0200,
    HorizontalWheel = 0x0400,
    Move = 0x0800,
    Button1 = 0x1000,
    Button2 = 0x2000,
    Button3 = 0x4000,
    Down = 0x8000,
    WheelRotationMask = 0x01FF
}

/// <summary>
/// FreeRDP extended pointer event flags.
/// </summary>
[Flags]
public enum RdpExtendedMouseFlags : ushort
{
    None = 0,
    Button1 = 0x0001,
    Button2 = 0x0002,
    Down = 0x8000
}

/// <summary>
/// FreeRDP focus and synchronize toggle flags.
/// </summary>
[Flags]
public enum RdpToggleFlags : ushort
{
    None = 0,
    ScrollLock = 0x0001,
    NumLock = 0x0002,
    CapsLock = 0x0004,
    KanaLock = 0x0008
}

/// <summary>
/// Identifies the certificate source.
/// </summary>
public enum RdpCertificateKind
{
    Unknown = 1,
    Changed = 2
}

/// <summary>
/// Stable certificate purpose and status flags reported by the native bridge.
/// </summary>
[Flags]
public enum RdpCertificateFlags
{
    None = 0,
    Legacy = 0x00000001,
    Gateway = 0x00000002,
    Redirect = 0x00000004,
    Mismatch = 0x00000008,
    Http = 0x00000010,
    Changed = 0x00000020,
    MatchLegacySha1 = 0x00000040,
    Pem = 0x00000080
}

/// <summary>
/// A non-negative rectangle in desktop pixels.
/// </summary>
public readonly record struct RdpPixelRect
{
    /// <summary>
    /// Creates a rectangle.
    /// </summary>
    public RdpPixelRect(int x, int y, int width, int height)
    {
        if (x < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(x), x, "Rectangle origin cannot be negative.");
        }

        if (y < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(y), y, "Rectangle origin cannot be negative.");
        }

        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Rectangle width must be positive.");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Rectangle height must be positive.");
        }

        if ((long)x + width > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, "Rectangle width overflows.");
        }

        if ((long)y + height > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Rectangle height overflows.");
        }

        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public int X { get; }

    public int Y { get; }

    public int Width { get; }

    public int Height { get; }

    internal bool IsValid => X >= 0 && Y >= 0 && Width > 0 && Height > 0;
}

/// <summary>
/// A copied snapshot of native frame metadata.
/// </summary>
public readonly record struct RdpFrameInfo(
    int Width,
    int Height,
    int Stride,
    ulong Generation,
    ulong Serial,
    RdpPixelRect? DirtyRegion);

/// <summary>
/// The result of a frame copy request.
/// </summary>
public readonly record struct RdpFrameReadResult(
    RdpOperationStatus Status,
    RdpFrameInfo? Frame);

/// <summary>
/// A validated input event ready for native queueing.
/// </summary>
public readonly record struct RdpInputEvent
{
    private const uint KeyboardMask = 0xC300;
    private const uint MouseMask = 0xFFFF;
    private const uint ExtendedMouseMask = 0x8003;
    private const uint ToggleMask = 0x000F;

    private RdpInputEvent(RdpInputType type, ushort flags, int code, int x, int y)
    {
        Type = type;
        Flags = flags;
        Code = code;
        X = x;
        Y = y;
    }

    public RdpInputType Type { get; }

    public ushort Flags { get; }

    public int Code { get; }

    public int X { get; }

    public int Y { get; }

    /// <summary>
    /// Creates a keyboard scan-code event.
    /// </summary>
    public static RdpInputEvent Keyboard(int scanCode, RdpKeyboardFlags flags)
    {
        ValidateCode(scanCode, byte.MaxValue, nameof(scanCode));
        ValidateFlags((uint)flags, KeyboardMask, nameof(flags));
        return new RdpInputEvent(RdpInputType.Keyboard, (ushort)flags, scanCode, 0, 0);
    }

    /// <summary>
    /// Creates a UTF-16 Unicode input event.
    /// </summary>
    public static RdpInputEvent Unicode(int codeUnit, RdpKeyboardFlags flags)
    {
        ValidateCode(codeUnit, ushort.MaxValue, nameof(codeUnit));
        ValidateFlags((uint)flags, KeyboardMask, nameof(flags));
        return new RdpInputEvent(RdpInputType.Unicode, (ushort)flags, codeUnit, 0, 0);
    }

    /// <summary>
    /// Creates a pointer event.
    /// </summary>
    public static RdpInputEvent Mouse(int x, int y, RdpMouseFlags flags)
    {
        ValidatePosition(x, y);
        ValidateFlags((uint)flags, MouseMask, nameof(flags));
        return new RdpInputEvent(RdpInputType.Mouse, (ushort)flags, 0, x, y);
    }

    /// <summary>
    /// Creates an extended pointer event.
    /// </summary>
    public static RdpInputEvent ExtendedMouse(int x, int y, RdpExtendedMouseFlags flags)
    {
        ValidatePosition(x, y);
        ValidateFlags((uint)flags, ExtendedMouseMask, nameof(flags));
        return new RdpInputEvent(RdpInputType.ExtendedMouse, (ushort)flags, 0, x, y);
    }

    /// <summary>
    /// Creates a focus-in event.
    /// </summary>
    public static RdpInputEvent FocusIn(RdpToggleFlags flags)
    {
        ValidateFlags((uint)flags, ToggleMask, nameof(flags));
        return new RdpInputEvent(RdpInputType.FocusIn, (ushort)flags, 0, 0, 0);
    }

    /// <summary>
    /// Creates a keyboard synchronize event.
    /// </summary>
    public static RdpInputEvent Synchronize(RdpToggleFlags flags)
    {
        ValidateFlags((uint)flags, ToggleMask, nameof(flags));
        return new RdpInputEvent(RdpInputType.Synchronize, (ushort)flags, 0, 0, 0);
    }

    private static void ValidateCode(int value, int maximum, string parameterName)
    {
        if (value < 0 || value > maximum)
        {
            throw new ArgumentOutOfRangeException(parameterName, value, "Input code is out of range.");
        }
    }

    private static void ValidatePosition(int x, int y)
    {
        if (x is < 0 or > ushort.MaxValue || y is < 0 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(x), "Pointer position is out of range.");
        }
    }

    private static void ValidateFlags(uint flags, uint mask, string parameterName)
    {
        if (flags > ushort.MaxValue || (flags & ~mask) != 0)
        {
            throw new ArgumentException("Input flags contain unsupported bits.", parameterName);
        }
    }
}

/// <summary>
/// A copied native status notification.
/// </summary>
public sealed record RdpSessionStatus
{
    public RdpSessionState State { get; init; }

    public RdpCancelReason CancelReason { get; init; }

    public int NativeStatus { get; init; }

    public uint FreeRdpError { get; init; }

    public uint LogonErrorInfo { get; init; }

    public uint LogonErrorType { get; init; }

    public string? ErrorName { get; init; }

    public string? ErrorCategory { get; init; }

    public string? Detail { get; init; }

    public Exception? Failure { get; init; }
}

/// <summary>
/// Describes an exception observed while managed callbacks or native work were running.
/// </summary>
public sealed record RdpSessionFault(Exception Exception, string Context)
{
    public bool IsClipboard { get; init; }
}

/// <summary>
/// Identifies a bridge validation or native lifecycle failure.
/// </summary>
public enum RdpBridgeFailureKind
{
    UnsupportedPlatform,
    InvalidLibraryPath,
    LibraryLoad,
    MissingExport,
    AbiVersion,
    Capabilities,
    FreeRdpVersion,
    WinPrVersion,
    Preflight,
    Create,
    Start,
    Cancel,
    Free,
    Callback
}

/// <summary>
/// Reports a bridge validation or native lifecycle failure without exposing secret data.
/// </summary>
public sealed class RdpBridgeException : Exception
{
    public RdpBridgeException(
        RdpBridgeFailureKind kind,
        string message,
        int? nativeStatus = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        NativeStatus = nativeStatus;
    }

    public RdpBridgeFailureKind Kind { get; }

    public int? NativeStatus { get; }
}
