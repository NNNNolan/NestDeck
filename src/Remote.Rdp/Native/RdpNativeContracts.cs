namespace Remote.Rdp.Native;

internal sealed record RdpNativeGateway(
    string Host,
    ushort Port,
    string Username,
    string Domain,
    ReadOnlyMemory<byte> Credential);

internal sealed record RdpNativeCreateRequest(
    string Host,
    ushort Port,
    string Username,
    string Domain,
    ReadOnlyMemory<byte> Credential,
    uint DesktopWidth,
    uint DesktopHeight,
    RdpNativeGateway? Gateway);

internal interface IRdpNativeBridge : IDisposable
{
    RdpNativeBridgeInfo Preflight();

    IRdpNativeSession Create(RdpNativeCreateRequest request, RdpNativeCallbacks callbacks);
}

internal interface IRdpNativeSession
{
    RdpNativeStatus Start();

    RdpNativeStatus Cancel(RdpCancelReason reason);

    RdpNativeStatus CopyFrame(
        RdpNativeRect region,
        Span<byte> destination,
        int destinationStride);

    RdpNativeStatus QueueInput(RdpNativeInputEvent input);

    RdpNativeStatus ClipboardGetGeneration(out ulong generation);

    RdpNativeStatus ClipboardPublishText(
        ReadOnlySpan<byte> text,
        out ulong revision);

    RdpNativeStatus ClipboardPublishFiles(
        IReadOnlyList<RdpNativeClipboardPublishFile> files,
        out ulong revision);

    RdpNativeStatus ClipboardRequestRemoteFile(
        RdpNativeClipboardLocalFileRequest request);

    RdpNativeStatus ClipboardRespondLocalFile(
        RdpNativeClipboardLocalFileResponse response);

    RdpNativeStatus ClipboardCancelFileContents(
        RdpNativeClipboardCancelRequest request);

    RdpNativeStatus Free();
}

internal static class RdpNativePreflightRules
{
    internal static void Validate(RdpNativeBridgeInfo info)
    {
        if (info.AbiVersion != RdpNativeConstants.AbiVersion)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.AbiVersion,
                $"Native RDP ABI {info.AbiVersion} is not supported.");
        }

        if (info.Capabilities != RdpNativeConstants.RequiredCapabilities)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Capabilities,
                $"Native RDP capabilities 0x{info.Capabilities:X8} are not supported.");
        }

        if (info.FreeRdpMajor != RdpNativeConstants.RequiredFreeRdpMajor ||
            info.FreeRdpMinor != RdpNativeConstants.RequiredFreeRdpMinor ||
            info.FreeRdpRevision != RdpNativeConstants.RequiredFreeRdpRevision)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.FreeRdpVersion,
                $"FreeRDP {info.FreeRdpMajor}.{info.FreeRdpMinor}.{info.FreeRdpRevision} is not supported.");
        }

        if (info.WinPrMajor != RdpNativeConstants.RequiredWinPrMajor ||
            info.WinPrMinor != RdpNativeConstants.RequiredWinPrMinor ||
            info.WinPrRevision != RdpNativeConstants.RequiredWinPrRevision)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.WinPrVersion,
                $"WinPR {info.WinPrMajor}.{info.WinPrMinor}.{info.WinPrRevision} is not supported.");
        }
    }
}

internal static class RdpNativeStatusMap
{
    internal static RdpOperationStatus ToOperationStatus(this RdpNativeStatus status)
    {
        return status switch
        {
            RdpNativeStatus.Ok => RdpOperationStatus.Ok,
            RdpNativeStatus.InvalidArgument => RdpOperationStatus.InvalidArgument,
            RdpNativeStatus.BufferTooSmall => RdpOperationStatus.BufferTooSmall,
            RdpNativeStatus.NotStarted => RdpOperationStatus.NotStarted,
            RdpNativeStatus.NotConnected => RdpOperationStatus.NotConnected,
            RdpNativeStatus.QueueFull => RdpOperationStatus.QueueFull,
            RdpNativeStatus.Cancelled => RdpOperationStatus.Cancelled,
            RdpNativeStatus.InvalidState => RdpOperationStatus.InvalidState,
            _ => RdpOperationStatus.NativeFailure
        };
    }
}
