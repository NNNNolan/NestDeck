using System.Runtime.InteropServices;

namespace Remote.Rdp.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpUtf8SliceV1
{
    public IntPtr Data;
    public nuint Length;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpSessionConfigV1
{
    public const int FixedSize = 152;

    public uint Size;
    public uint DesktopWidth;
    public uint DesktopHeight;
    public uint UseNla;
    public ushort Port;
    public ushort GatewayPort;
    public uint Reserved;
    public RemoteRdpUtf8SliceV1 Host;
    public RemoteRdpUtf8SliceV1 Username;
    public RemoteRdpUtf8SliceV1 Credential;
    public RemoteRdpUtf8SliceV1 Domain;
    public RemoteRdpUtf8SliceV1 GatewayHost;
    public RemoteRdpUtf8SliceV1 GatewayUsername;
    public RemoteRdpUtf8SliceV1 GatewayCredential;
    public RemoteRdpUtf8SliceV1 GatewayDomain;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpStatusEventV1
{
    public const int FixedSize = 56;

    public uint Size;
    public uint State;
    public uint CancelReason;
    public uint FreeRdpError;
    public int Status;
    public uint LogonErrorInfo;
    public uint LogonErrorType;
    public IntPtr FreeRdpErrorName;
    public IntPtr FreeRdpErrorCategory;
    public IntPtr Detail;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpFrameInfoV1
{
    public const int FixedSize = 56;

    public uint Size;
    public uint Width;
    public uint Height;
    public uint Stride;
    public uint Format;
    public uint DirtyX;
    public uint DirtyY;
    public uint DirtyWidth;
    public uint DirtyHeight;
    public ulong Generation;
    public ulong Serial;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpRectV1
{
    public const uint FixedSize = 20;

    public uint Size;
    public uint X;
    public uint Y;
    public uint Width;
    public uint Height;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpInputEventV1
{
    public const int FixedSize = 24;

    public uint Size;
    public uint Type;
    public uint Flags;
    public uint Code;
    public uint X;
    public uint Y;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpCertificateRequestV1
{
    public const int FixedSize = 48;

    public uint Size;
    public uint Kind;
    public uint Flags;
    public ushort Port;
    public ushort Reserved;
    public ulong RequestId;
    public IntPtr Host;
    public IntPtr CertificateData;
    public nuint CertificateLength;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpCallbacksV1
{
    public const int FixedSize = 40;

    public uint Size;
    public uint Reserved;
    public IntPtr User;
    public IntPtr Status;
    public IntPtr Frame;
    public IntPtr Certificate;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpClipboardFileV1
{
    public const int FixedSize = 40;

    public uint Size;
    public uint Flags;
    public uint ListIndex;
    public uint Reserved;
    public ulong FileSize;
    public IntPtr Name;
    public nuint NameLength;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpClipboardPublishFileV1
{
    public const int FixedSize = 32;

    public uint Size;
    public uint Flags;
    public ulong FileSize;
    public IntPtr Name;
    public nuint NameLength;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpClipboardFileContentsRequestV1
{
    public const int FixedSize = 40;

    public uint Size;
    public uint Flags;
    public uint StreamId;
    public uint ListIndex;
    public ulong Generation;
    public ulong Offset;
    public uint Length;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpClipboardLocalFileResponseV1
{
    public const int FixedSize = 48;

    public uint Size;
    public int Status;
    public ulong Generation;
    public uint StreamId;
    public uint Reserved;
    public ulong FileSize;
    public IntPtr Data;
    public nuint DataLength;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpClipboardRemoteFileChunkV1
{
    public const int FixedSize = 56;

    public uint Size;
    public int Status;
    public ulong Generation;
    public uint StreamId;
    public uint ListIndex;
    public ulong Offset;
    public ulong FileSize;
    public IntPtr Data;
    public nuint DataLength;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpClipboardCancelV1
{
    public const int FixedSize = 24;

    public uint Size;
    public uint Flags;
    public ulong Generation;
    public uint StreamId;
    public uint Reserved;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RemoteRdpClipboardCallbacksV1
{
    public const int FixedSize = 64;

    public uint Size;
    public uint Reserved;
    public IntPtr User;
    public IntPtr State;
    public IntPtr Publication;
    public IntPtr Text;
    public IntPtr Files;
    public IntPtr LocalFileRequest;
    public IntPtr RemoteFileContents;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RemoteRdpVersionInfoV1
{
    public const int FixedSize = 104;
    public const int VersionTextSize = 32;

    public uint Size;
    public uint AbiVersion;
    public uint FreeRdpMajor;
    public uint FreeRdpMinor;
    public uint FreeRdpRevision;
    public uint WinPrMajor;
    public uint WinPrMinor;
    public uint WinPrRevision;
    public uint Capabilities;
    public uint Reserved;
    public fixed byte FreeRdpVersion[VersionTextSize];
    public fixed byte WinPrVersion[VersionTextSize];
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate uint RemoteRdpAbiVersionDelegate();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate uint RemoteRdpCapabilitiesDelegate();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpGetVersionInfoDelegate(
    ref RemoteRdpVersionInfoV1 info,
    uint infoSize);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionCreateDelegate(
    ref RemoteRdpSessionConfigV1 config,
    ref RemoteRdpCallbacksV1 callbacks,
    out IntPtr session);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionStartDelegate(IntPtr session);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionCancelDelegate(IntPtr session, uint reason);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionResolveCertificateDelegate(
    IntPtr session,
    ulong requestId,
    uint decision);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionCopyFrameDelegate(
    IntPtr session,
    ref RemoteRdpRectV1 rect,
    IntPtr destination,
    nuint destinationSize,
    uint destinationStride);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionQueueInputDelegate(
    IntPtr session,
    ref RemoteRdpInputEventV1 input);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionRegisterClipboardCallbacksDelegate(
    IntPtr session,
    ref RemoteRdpClipboardCallbacksV1 callbacks);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionClipboardGetGenerationDelegate(
    IntPtr session,
    out ulong generation);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionClipboardPublishTextDelegate(
    IntPtr session,
    ref RemoteRdpUtf8SliceV1 text,
    out ulong revision);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionClipboardPublishFilesDelegate(
    IntPtr session,
    IntPtr files,
    uint fileCount,
    out ulong revision);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionClipboardRequestRemoteFileDelegate(
    IntPtr session,
    ref RemoteRdpClipboardFileContentsRequestV1 request);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionClipboardRespondLocalFileDelegate(
    IntPtr session,
    ref RemoteRdpClipboardLocalFileResponseV1 response);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionClipboardCancelFileContentsDelegate(
    IntPtr session,
    ref RemoteRdpClipboardCancelV1 request);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int RemoteRdpSessionFreeDelegate(IntPtr session);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpStatusCallbackV1(IntPtr user, IntPtr status);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpFrameCallbackV1(IntPtr user, IntPtr frame);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpCertificateCallbackV1(IntPtr user, IntPtr request);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpClipboardStateCallbackV1(IntPtr user, uint state);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpClipboardPublicationCallbackV1(
    IntPtr user,
    ulong revision,
    int status);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpClipboardTextCallbackV1(
    IntPtr user,
    ulong generation,
    IntPtr text,
    nuint length,
    int status);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpClipboardFilesCallbackV1(
    IntPtr user,
    ulong generation,
    IntPtr files,
    uint fileCount,
    int status);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpClipboardLocalFileRequestCallbackV1(
    IntPtr user,
    IntPtr request);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void RemoteRdpClipboardRemoteFileContentsCallbackV1(
    IntPtr user,
    IntPtr chunk);

internal static class RdpNativeConstants
{
    internal const uint AbiVersion = 1;
    internal const uint RequiredCapabilities = 0x0000006F;
    internal const uint RequiredFreeRdpMajor = 3;
    internal const uint RequiredFreeRdpMinor = 34;
    internal const uint RequiredFreeRdpRevision = 1;
    internal const uint RequiredWinPrMajor = 3;
    internal const uint RequiredWinPrMinor = 34;
    internal const uint RequiredWinPrRevision = 1;
    internal const uint PixelFormatBgra32 = 1;
    internal const uint MaxDimension = 8192;
    internal const nuint MaxFrameBytes = (nuint)8192 * 8192 * 4;
    internal const int MaxCertificateBytes = 4 * 1024 * 1024;
    internal const int MaxClipboardTextBytes = 16 * 1024 * 1024;
    internal const int MaxClipboardFileCount = 1024;
    internal const int MaxClipboardNameChars = 260;
    internal const int MaxClipboardRangeBytes = 4 * 1024 * 1024;
    internal const int MaxClipboardRequestCount = 64;
    internal const ulong MaxClipboardFileBytes = 0x7FFFFFFFUL;
    internal const ulong MaxClipboardTotalBytes = MaxClipboardFileBytes;
    internal const uint ClipboardFileDirectory = 0x00000001;
    internal const uint ClipboardFileSizeKnown = 0x00000002;
    internal const uint ClipboardContentsSize = 0x00000001;
    internal const uint ClipboardContentsRange = 0x00000002;
    internal const uint ClipboardCancelAll = 0x00000001;
}

internal static class RdpNativeExportNames
{
    internal const string AbiVersion = "remote_rdp_abi_version";
    internal const string Capabilities = "remote_rdp_capabilities";
    internal const string GetVersionInfo = "remote_rdp_get_version_info";
    internal const string SessionCreate = "remote_rdp_session_create";
    internal const string SessionStart = "remote_rdp_session_start";
    internal const string SessionCancel = "remote_rdp_session_cancel";
    internal const string SessionResolveCertificate = "remote_rdp_session_resolve_certificate";
    internal const string SessionCopyFrame = "remote_rdp_session_copy_frame";
    internal const string SessionQueueInput = "remote_rdp_session_queue_input";
    internal const string SessionRegisterClipboardCallbacks =
        "remote_rdp_session_register_clipboard_callbacks";
    internal const string SessionClipboardGetGeneration =
        "remote_rdp_session_clipboard_get_generation";
    internal const string SessionClipboardPublishText =
        "remote_rdp_session_clipboard_publish_text";
    internal const string SessionClipboardPublishFiles =
        "remote_rdp_session_clipboard_publish_files";
    internal const string SessionClipboardRequestRemoteFile =
        "remote_rdp_session_clipboard_request_remote_file";
    internal const string SessionClipboardRespondLocalFile =
        "remote_rdp_session_clipboard_respond_local_file";
    internal const string SessionClipboardCancelFileContents =
        "remote_rdp_session_clipboard_cancel_file_contents";
    internal const string SessionFree = "remote_rdp_session_free";

    internal static readonly string[] All =
    [
        AbiVersion,
        Capabilities,
        GetVersionInfo,
        SessionCreate,
        SessionStart,
        SessionCancel,
        SessionResolveCertificate,
        SessionCopyFrame,
        SessionQueueInput,
        SessionRegisterClipboardCallbacks,
        SessionClipboardGetGeneration,
        SessionClipboardPublishText,
        SessionClipboardPublishFiles,
        SessionClipboardRequestRemoteFile,
        SessionClipboardRespondLocalFile,
        SessionClipboardCancelFileContents,
        SessionFree
    ];
}

internal enum RdpNativeStatus
{
    Ok = 0,
    InvalidArgument = 1,
    BufferTooSmall = 2,
    OutOfMemory = 3,
    ThreadFailed = 4,
    AlreadyStarted = 5,
    NotStarted = 6,
    NotConnected = 7,
    QueueFull = 8,
    InvalidState = 9,
    CertificateNotPending = 10,
    BlockedInCallback = 11,
    FreeRdpFailed = 12,
    GdiFailed = 13,
    PlatformFailed = 14,
    InternalError = 15,
    Cancelled = 16,
    ClipboardUnavailable = 17,
    ClipboardFormatUnavailable = 18,
    ClipboardRemoteRejected = 19,
    StaleClipboardGeneration = 20,
    ClipboardFileTooLarge = 21,
    ClipboardRequestLimit = 22
}

internal enum RdpNativeConnectionState
{
    Connected = 1,
    Disconnected = 2,
    Failed = 3,
    Cancelled = 4
}

internal readonly record struct RdpNativeBridgeInfo(
    uint AbiVersion,
    uint Capabilities,
    uint FreeRdpMajor,
    uint FreeRdpMinor,
    uint FreeRdpRevision,
    uint WinPrMajor,
    uint WinPrMinor,
    uint WinPrRevision,
    string FreeRdpVersion,
    string WinPrVersion);

internal readonly record struct RdpNativeStatusEvent(
    uint State,
    uint CancelReason,
    uint FreeRdpError,
    int Status,
    uint LogonErrorInfo,
    uint LogonErrorType,
    string? ErrorName,
    string? ErrorCategory,
    string? Detail);

internal readonly record struct RdpNativeFrameInfo(
    uint Width,
    uint Height,
    uint Stride,
    uint Format,
    uint DirtyX,
    uint DirtyY,
    uint DirtyWidth,
    uint DirtyHeight,
    ulong Generation,
    ulong Serial);

internal readonly record struct RdpNativeCertificateRequest(
    uint Kind,
    uint Flags,
    ushort Port,
    ulong RequestId,
    string Host,
    byte[] Pem);

internal readonly record struct RdpNativeInputEvent(
    RdpInputType Type,
    ushort Flags,
    int Code,
    int X,
    int Y);

internal readonly record struct RdpNativeRect(
    int X,
    int Y,
    int Width,
    int Height);

internal enum RdpNativeClipboardState : uint
{
    Unavailable = 0,
    Ready = 1,
    Disconnected = 2
}

internal readonly record struct RdpNativeClipboardPublication(
    ulong Revision,
    int Status);

internal readonly record struct RdpNativeClipboardText(
    ulong Generation,
    string Text,
    int Status);

internal readonly record struct RdpNativeClipboardFile(
    uint ListIndex,
    uint Flags,
    ulong FileSize,
    string Name);

internal readonly record struct RdpNativeClipboardPublishFile(
    uint Flags,
    ulong FileSize,
    string Name);

internal readonly record struct RdpNativeClipboardFileList(
    ulong Generation,
    IReadOnlyList<RdpNativeClipboardFile> Files,
    int Status);

internal enum RdpNativeClipboardContentsKind : uint
{
    Size = 1,
    Range = 2
}

internal readonly record struct RdpNativeClipboardLocalFileRequest(
    RdpNativeClipboardContentsKind Kind,
    uint StreamId,
    uint ListIndex,
    ulong Generation,
    ulong Offset,
    uint Length);

internal readonly record struct RdpNativeClipboardLocalFileResponse(
    ulong Generation,
    uint StreamId,
    RdpNativeStatus Status,
    ulong FileSize,
    ReadOnlyMemory<byte> Data);

internal readonly record struct RdpNativeClipboardRemoteFileChunk(
    int Status,
    ulong Generation,
    uint StreamId,
    uint ListIndex,
    ulong Offset,
    ulong FileSize,
    ReadOnlyMemory<byte> Data);

internal readonly record struct RdpNativeClipboardCancelRequest(
    uint Flags,
    ulong Generation,
    uint StreamId);

internal delegate void RdpNativeStatusNotification(RdpNativeStatusEvent status);

internal delegate void RdpNativeFrameNotification(RdpNativeFrameInfo frame);

internal enum RdpNativeCertificateDecision
{
    Deny = 0,
    AcceptStore = 1,
    AcceptOnce = 2
}

internal delegate RdpNativeCertificateDecision RdpNativeCertificateNotification(
    RdpNativeCertificateRequest certificate);

internal delegate void RdpNativeClipboardStateNotification(
    RdpNativeClipboardState state);

internal delegate void RdpNativeClipboardPublicationNotification(
    RdpNativeClipboardPublication publication);

internal delegate void RdpNativeClipboardTextNotification(
    RdpNativeClipboardText text);

internal delegate void RdpNativeClipboardFilesNotification(
    RdpNativeClipboardFileList files);

internal delegate void RdpNativeClipboardLocalFileRequestNotification(
    RdpNativeClipboardLocalFileRequest request);

internal delegate void RdpNativeClipboardRemoteFileChunkNotification(
    RdpNativeClipboardRemoteFileChunk chunk);

internal sealed record RdpNativeClipboardCallbacks(
    RdpNativeClipboardStateNotification State,
    RdpNativeClipboardPublicationNotification Publication,
    RdpNativeClipboardTextNotification Text,
    RdpNativeClipboardFilesNotification Files,
    RdpNativeClipboardLocalFileRequestNotification LocalFileRequest,
    RdpNativeClipboardRemoteFileChunkNotification RemoteFileContents,
    Action<Exception> CallbackFault);

internal sealed record RdpNativeCallbacks(
    RdpNativeStatusNotification Status,
    RdpNativeFrameNotification Frame,
    RdpNativeCertificateNotification Certificate,
    Action<Exception> CallbackFault)
{
    public RdpNativeClipboardCallbacks? Clipboard { get; init; }
}
