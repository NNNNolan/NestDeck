using System.Runtime.InteropServices;
using System.Text;

namespace Remote.Rdp.Native;

internal sealed class NativeRdpBridge : IRdpNativeBridge
{
    private readonly IntPtr _library;
    private readonly NativeLibraryLifetime _libraryLifetime;
    private readonly RemoteRdpAbiVersionDelegate _abiVersion;
    private readonly RemoteRdpCapabilitiesDelegate _capabilities;
    private readonly RemoteRdpGetVersionInfoDelegate _getVersionInfo;
    private readonly RemoteRdpSessionCreateDelegate _sessionCreate;
    private readonly RemoteRdpSessionStartDelegate _sessionStart;
    private readonly RemoteRdpSessionCancelDelegate _sessionCancel;
    private readonly RemoteRdpSessionResolveCertificateDelegate _sessionResolveCertificate;
    private readonly RemoteRdpSessionCopyFrameDelegate _sessionCopyFrame;
    private readonly RemoteRdpSessionQueueInputDelegate _sessionQueueInput;
    private readonly RemoteRdpSessionRegisterClipboardCallbacksDelegate
        _sessionRegisterClipboardCallbacks;
    private readonly RemoteRdpSessionClipboardGetGenerationDelegate
        _sessionClipboardGetGeneration;
    private readonly RemoteRdpSessionClipboardPublishTextDelegate
        _sessionClipboardPublishText;
    private readonly RemoteRdpSessionClipboardPublishFilesDelegate
        _sessionClipboardPublishFiles;
    private readonly RemoteRdpSessionClipboardRequestRemoteFileDelegate
        _sessionClipboardRequestRemoteFile;
    private readonly RemoteRdpSessionClipboardRespondLocalFileDelegate
        _sessionClipboardRespondLocalFile;
    private readonly RemoteRdpSessionClipboardCancelFileContentsDelegate
        _sessionClipboardCancelFileContents;
    private readonly RemoteRdpSessionFreeDelegate _sessionFree;
    private int _disposed;

    private NativeRdpBridge(IntPtr library)
    {
        _library = library;
        _abiVersion = GetDelegate<RemoteRdpAbiVersionDelegate>(RdpNativeExportNames.AbiVersion);
        _capabilities = GetDelegate<RemoteRdpCapabilitiesDelegate>(RdpNativeExportNames.Capabilities);
        _getVersionInfo = GetDelegate<RemoteRdpGetVersionInfoDelegate>(
            RdpNativeExportNames.GetVersionInfo);
        _sessionCreate = GetDelegate<RemoteRdpSessionCreateDelegate>(
            RdpNativeExportNames.SessionCreate);
        _sessionStart = GetDelegate<RemoteRdpSessionStartDelegate>(
            RdpNativeExportNames.SessionStart);
        _sessionCancel = GetDelegate<RemoteRdpSessionCancelDelegate>(
            RdpNativeExportNames.SessionCancel);
        _sessionResolveCertificate = GetDelegate<RemoteRdpSessionResolveCertificateDelegate>(
            RdpNativeExportNames.SessionResolveCertificate);
        _sessionCopyFrame = GetDelegate<RemoteRdpSessionCopyFrameDelegate>(
            RdpNativeExportNames.SessionCopyFrame);
        _sessionQueueInput = GetDelegate<RemoteRdpSessionQueueInputDelegate>(
            RdpNativeExportNames.SessionQueueInput);
        _sessionRegisterClipboardCallbacks =
            GetDelegate<RemoteRdpSessionRegisterClipboardCallbacksDelegate>(
                RdpNativeExportNames.SessionRegisterClipboardCallbacks);
        _sessionClipboardGetGeneration =
            GetDelegate<RemoteRdpSessionClipboardGetGenerationDelegate>(
                RdpNativeExportNames.SessionClipboardGetGeneration);
        _sessionClipboardPublishText =
            GetDelegate<RemoteRdpSessionClipboardPublishTextDelegate>(
                RdpNativeExportNames.SessionClipboardPublishText);
        _sessionClipboardPublishFiles =
            GetDelegate<RemoteRdpSessionClipboardPublishFilesDelegate>(
                RdpNativeExportNames.SessionClipboardPublishFiles);
        _sessionClipboardRequestRemoteFile =
            GetDelegate<RemoteRdpSessionClipboardRequestRemoteFileDelegate>(
                RdpNativeExportNames.SessionClipboardRequestRemoteFile);
        _sessionClipboardRespondLocalFile =
            GetDelegate<RemoteRdpSessionClipboardRespondLocalFileDelegate>(
                RdpNativeExportNames.SessionClipboardRespondLocalFile);
        _sessionClipboardCancelFileContents =
            GetDelegate<RemoteRdpSessionClipboardCancelFileContentsDelegate>(
                RdpNativeExportNames.SessionClipboardCancelFileContents);
        _sessionFree = GetDelegate<RemoteRdpSessionFreeDelegate>(RdpNativeExportNames.SessionFree);
        _libraryLifetime = new NativeLibraryLifetime(() => NativeLibrary.Free(library));
    }

    internal static string DefaultLibraryPath =>
        Path.GetFullPath(
            Path.Combine(
                AppContext.BaseDirectory,
                "runtimes",
                "win-x64",
                "native",
                "Remote.FreeRdp.Bridge.dll"));

    internal static NativeRdpBridge Load(string? explicitPath = null)
    {
        if (!OperatingSystem.IsWindows() ||
            RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.UnsupportedPlatform,
                "Remote RDP requires Windows x64.");
        }

        var path = ResolveLibraryPath(explicitPath);
        IntPtr library;
        try
        {
            library = NativeLibrary.Load(
                path,
                typeof(NativeRdpBridge).Assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies |
                DllImportSearchPath.System32);
        }
        catch (Exception exception)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.LibraryLoad,
                $"Unable to load the native RDP bridge from '{path}'.",
                innerException: exception);
        }

        try
        {
            return new NativeRdpBridge(library);
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    internal static string ResolveLibraryPath(string? explicitPath)
    {
        if (explicitPath is null)
        {
            return DefaultLibraryPath;
        }

        if (string.IsNullOrWhiteSpace(explicitPath) ||
            !Path.IsPathFullyQualified(explicitPath))
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.InvalidLibraryPath,
                "An explicit native RDP bridge path must be absolute.");
        }

        return Path.GetFullPath(explicitPath);
    }

    public unsafe RdpNativeBridgeInfo Preflight()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var abiVersion = _abiVersion();
        var capabilities = _capabilities();
        var version = default(RemoteRdpVersionInfoV1);
        var status = _getVersionInfo(ref version, RemoteRdpVersionInfoV1.FixedSize);
        if (status != (int)RdpNativeStatus.Ok ||
            version.Size < RemoteRdpVersionInfoV1.FixedSize)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.Preflight,
                "The native RDP bridge returned an invalid version payload.",
                status);
        }

        var info = new RdpNativeBridgeInfo(
            abiVersion,
            capabilities,
            version.FreeRdpMajor,
            version.FreeRdpMinor,
            version.FreeRdpRevision,
            version.WinPrMajor,
            version.WinPrMinor,
            version.WinPrRevision,
            ReadFixedUtf8(version.FreeRdpVersion, RemoteRdpVersionInfoV1.VersionTextSize),
            ReadFixedUtf8(version.WinPrVersion, RemoteRdpVersionInfoV1.VersionTextSize));

        RdpNativePreflightRules.Validate(info);
        return info;
    }

    public IRdpNativeSession Create(
        RdpNativeCreateRequest request,
        RdpNativeCallbacks callbacks)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(callbacks);

        using var configBuffer = new RdpNativeSessionConfig(request);
        var registration = new CallbackRegistration(callbacks);
        NativeLibraryLifetime.Lease? libraryLease = null;
        try
        {
            libraryLease = _libraryLifetime.Acquire();
            var config = configBuffer.Value;
            var nativeCallbacks = registration.ToNative();
            var status = _sessionCreate(ref config, ref nativeCallbacks, out var handle);
            if (status != (int)RdpNativeStatus.Ok || handle == IntPtr.Zero)
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Create,
                    "The native RDP session could not be created.",
                    status);
            }

            var session = new NativeRdpSession(
                handle,
                registration,
                libraryLease,
                _sessionStart,
                _sessionCancel,
                _sessionResolveCertificate,
                _sessionCopyFrame,
                _sessionQueueInput,
                _sessionClipboardGetGeneration,
                _sessionClipboardPublishText,
                _sessionClipboardPublishFiles,
                _sessionClipboardRequestRemoteFile,
                _sessionClipboardRespondLocalFile,
                _sessionClipboardCancelFileContents,
                _sessionFree);
            if (callbacks.Clipboard is not null)
            {
                var clipboard = registration.ToNativeClipboard();
                var clipboardStatus = _sessionRegisterClipboardCallbacks(
                    handle,
                    ref clipboard);
                if (clipboardStatus != (int)RdpNativeStatus.Ok)
                {
                    var freeStatus = session.Free();
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Create,
                        "The native RDP clipboard callbacks could not be registered.",
                        clipboardStatus,
                        freeStatus == RdpNativeStatus.Ok
                            ? null
                            : new RdpBridgeException(
                                RdpBridgeFailureKind.Free,
                                "The native RDP session could not be freed after clipboard registration failed.",
                                (int)freeStatus));
                }
            }

            registration.AttachCertificateResolver(session.ResolveCertificate);
            libraryLease = null;
            return session;
        }
        catch
        {
            registration.Dispose();
            libraryLease?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _libraryLifetime.ReleaseOwner();
    }

    private IntPtr GetExport(string name)
    {
        try
        {
            var address = NativeLibrary.GetExport(_library, name);
            if (address == IntPtr.Zero)
            {
                throw new EntryPointNotFoundException(name);
            }

            return address;
        }
        catch (Exception exception)
        {
            throw new RdpBridgeException(
                RdpBridgeFailureKind.MissingExport,
                $"The native RDP bridge is missing export '{name}'.",
                innerException: exception);
        }
    }

    private T GetDelegate<T>(string name)
        where T : Delegate
    {
        return Marshal.GetDelegateForFunctionPointer<T>(GetExport(name));
    }

    private static unsafe string ReadFixedUtf8(byte* value, int length)
    {
        var span = new ReadOnlySpan<byte>(value, length);
        var terminator = span.IndexOf((byte)0);
        if (terminator >= 0)
        {
            span = span[..terminator];
        }

        return Encoding.UTF8.GetString(span);
    }

    internal sealed class CallbackRegistration : IDisposable
    {
        private readonly object _faultGate = new();
        private readonly RdpNativeCallbacks _callbacks;
        private readonly RemoteRdpStatusCallbackV1 _status;
        private readonly RemoteRdpFrameCallbackV1 _frame;
        private readonly RemoteRdpCertificateCallbackV1 _certificate;
        private readonly RemoteRdpClipboardStateCallbackV1? _clipboardState;
        private readonly RemoteRdpClipboardPublicationCallbackV1? _clipboardPublication;
        private readonly RemoteRdpClipboardTextCallbackV1? _clipboardText;
        private readonly RemoteRdpClipboardFilesCallbackV1? _clipboardFiles;
        private readonly RemoteRdpClipboardLocalFileRequestCallbackV1?
            _clipboardLocalFileRequest;
        private readonly RemoteRdpClipboardRemoteFileContentsCallbackV1?
            _clipboardRemoteFileContents;
        private GCHandle _user;
        private Func<ulong, uint, RdpNativeStatus>? _resolveCertificate;
        private Exception? _firstFault;
        private Exception? _faultNotificationFailure;
        private bool _disposed;

        internal CallbackRegistration(RdpNativeCallbacks callbacks)
        {
            _callbacks = callbacks;
            _status = OnStatus;
            _frame = OnFrame;
            _certificate = OnCertificate;
            if (callbacks.Clipboard is not null)
            {
                _clipboardState = OnClipboardState;
                _clipboardPublication = OnClipboardPublication;
                _clipboardText = OnClipboardText;
                _clipboardFiles = OnClipboardFiles;
                _clipboardLocalFileRequest = OnClipboardLocalFileRequest;
                _clipboardRemoteFileContents = OnClipboardRemoteFileContents;
            }

            _user = GCHandle.Alloc(this, GCHandleType.Normal);
        }

        internal void AttachCertificateResolver(
            Func<ulong, uint, RdpNativeStatus> resolveCertificate)
        {
            ArgumentNullException.ThrowIfNull(resolveCertificate);
            _resolveCertificate = resolveCertificate;
        }

        internal Exception? FirstFault
        {
            get
            {
                lock (_faultGate)
                {
                    return _firstFault;
                }
            }
        }

        internal Exception? FaultNotificationFailure
        {
            get
            {
                lock (_faultGate)
                {
                    return _faultNotificationFailure;
                }
            }
        }

        internal RemoteRdpCallbacksV1 ToNative()
        {
            return new RemoteRdpCallbacksV1
            {
                Size = RemoteRdpCallbacksV1.FixedSize,
                Reserved = 0,
                User = GCHandle.ToIntPtr(_user),
                Status = Marshal.GetFunctionPointerForDelegate(_status),
                Frame = Marshal.GetFunctionPointerForDelegate(_frame),
                Certificate = Marshal.GetFunctionPointerForDelegate(_certificate)
            };
        }

        internal RemoteRdpClipboardCallbacksV1 ToNativeClipboard()
        {
            if (_callbacks.Clipboard is null ||
                _clipboardState is null ||
                _clipboardPublication is null ||
                _clipboardText is null ||
                _clipboardFiles is null ||
                _clipboardLocalFileRequest is null ||
                _clipboardRemoteFileContents is null)
            {
                throw new InvalidOperationException(
                    "The native RDP clipboard callbacks were not configured.");
            }

            return new RemoteRdpClipboardCallbacksV1
            {
                Size = RemoteRdpClipboardCallbacksV1.FixedSize,
                Reserved = 0,
                User = GCHandle.ToIntPtr(_user),
                State = Marshal.GetFunctionPointerForDelegate(_clipboardState),
                Publication = Marshal.GetFunctionPointerForDelegate(_clipboardPublication),
                Text = Marshal.GetFunctionPointerForDelegate(_clipboardText),
                Files = Marshal.GetFunctionPointerForDelegate(_clipboardFiles),
                LocalFileRequest =
                    Marshal.GetFunctionPointerForDelegate(_clipboardLocalFileRequest),
                RemoteFileContents =
                    Marshal.GetFunctionPointerForDelegate(_clipboardRemoteFileContents)
            };
        }

        internal void OnStatus(IntPtr user, IntPtr status)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                if (status == IntPtr.Zero)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP bridge returned a null status payload.");
                }

                var value = Marshal.PtrToStructure<RemoteRdpStatusEventV1>(status);
                if (value.Size < RemoteRdpStatusEventV1.FixedSize)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP status payload is too small.");
                }

                _callbacks.Status(
                    new RdpNativeStatusEvent(
                        value.State,
                        value.CancelReason,
                        value.FreeRdpError,
                        value.Status,
                        value.LogonErrorInfo,
                        value.LogonErrorType,
                        Marshal.PtrToStringUTF8(value.FreeRdpErrorName),
                        Marshal.PtrToStringUTF8(value.FreeRdpErrorCategory),
                        Marshal.PtrToStringUTF8(value.Detail)));
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        internal void OnFrame(IntPtr user, IntPtr frame)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                if (frame == IntPtr.Zero)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP bridge returned a null frame payload.");
                }

                var value = Marshal.PtrToStructure<RemoteRdpFrameInfoV1>(frame);
                if (value.Size < RemoteRdpFrameInfoV1.FixedSize)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP frame payload is too small.");
                }

                _callbacks.Frame(
                    new RdpNativeFrameInfo(
                        value.Width,
                        value.Height,
                        value.Stride,
                        value.Format,
                        value.DirtyX,
                        value.DirtyY,
                        value.DirtyWidth,
                        value.DirtyHeight,
                        value.Generation,
                        value.Serial));
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        internal void OnCertificate(IntPtr user, IntPtr request)
        {
            using var scope = RdpCallbackContext.Enter();
            var requestId = 0UL;
            var decision = RdpNativeCertificateDecision.Deny;
            try
            {
                ValidateUser(user);
                if (request == IntPtr.Zero)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP bridge returned a null certificate payload.");
                }

                var value = Marshal.PtrToStructure<RemoteRdpCertificateRequestV1>(request);
                if (value.Size < RemoteRdpCertificateRequestV1.FixedSize)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP certificate payload is invalid.");
                }

                requestId = value.RequestId;
                if (requestId == 0)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP certificate request id is missing.");
                }

                if (value.CertificateLength > RdpNativeConstants.MaxCertificateBytes)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP certificate payload is invalid.");
                }

                if (value.CertificateLength > 0 &&
                    value.CertificateData == IntPtr.Zero)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP certificate payload is missing.");
                }

                var host = Marshal.PtrToStringUTF8(value.Host);
                if (string.IsNullOrEmpty(host))
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP certificate host is missing.");
                }

                var length = checked((int)value.CertificateLength);
                var pem = new byte[length];
                if (length > 0)
                {
                    Marshal.Copy(value.CertificateData, pem, 0, length);
                }

                var managedDecision = _callbacks.Certificate(
                    new RdpNativeCertificateRequest(
                        value.Kind,
                        value.Flags,
                        value.Port,
                        value.RequestId,
                        host,
                        pem));
                if (managedDecision is not RdpNativeCertificateDecision.Deny and
                    not RdpNativeCertificateDecision.AcceptOnce)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The managed RDP certificate decision is not supported.");
                }

                decision = managedDecision;
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
            finally
            {
                try
                {
                    if (requestId != 0)
                    {
                        var resolver = _resolveCertificate ??
                            throw new RdpBridgeException(
                                RdpBridgeFailureKind.Callback,
                                "The native certificate resolver is unavailable.");
                        var status = resolver(requestId, (uint)decision);
                        if (status is not RdpNativeStatus.Ok and
                            not RdpNativeStatus.CertificateNotPending)
                        {
                            throw new RdpBridgeException(
                                RdpBridgeFailureKind.Callback,
                                "The native certificate decision could not be delivered.",
                                (int)status);
                        }
                    }
                }
                catch (Exception exception)
                {
                    ReportFault(exception);
                }
            }
        }

        internal void OnClipboardState(IntPtr user, uint state)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                if (state > (uint)RdpNativeClipboardState.Disconnected)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard state is invalid.");
                }

                _callbacks.Clipboard!.State((RdpNativeClipboardState)state);
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        internal void OnClipboardPublication(IntPtr user, ulong revision, int status)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                if (revision == 0)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard publication revision is invalid.");
                }

                _callbacks.Clipboard!.Publication(
                    new RdpNativeClipboardPublication(revision, status));
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        internal void OnClipboardText(
            IntPtr user,
            ulong generation,
            IntPtr text,
            nuint length,
            int status)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                var value = status == (int)RdpNativeStatus.Ok
                    ? ReadClipboardText(generation, text, length)
                    : new RdpNativeClipboardText(generation, string.Empty, status);
                _callbacks.Clipboard!.Text(value);
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        internal void OnClipboardFiles(
            IntPtr user,
            ulong generation,
            IntPtr files,
            uint fileCount,
            int status)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                var value = status == (int)RdpNativeStatus.Ok
                    ? ReadClipboardFiles(generation, files, fileCount)
                    : new RdpNativeClipboardFileList(generation, [], status);
                _callbacks.Clipboard!.Files(value);
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        internal void OnClipboardLocalFileRequest(IntPtr user, IntPtr request)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                if (request == IntPtr.Zero)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file request is missing.");
                }

                var value = Marshal.PtrToStructure<RemoteRdpClipboardFileContentsRequestV1>(
                    request);
                if (value.Size < RemoteRdpClipboardFileContentsRequestV1.FixedSize ||
                    value.Generation == 0 ||
                    value.ListIndex >= RdpNativeConstants.MaxClipboardFileCount ||
                    value.Flags is not RdpNativeConstants.ClipboardContentsSize and
                        not RdpNativeConstants.ClipboardContentsRange ||
                    value.Reserved != 0 ||
                    (value.Flags == RdpNativeConstants.ClipboardContentsRange &&
                     (value.Length == 0 ||
                      value.Length > RdpNativeConstants.MaxClipboardRangeBytes)) ||
                    (value.Flags == RdpNativeConstants.ClipboardContentsSize &&
                     value.Length != 0))
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file request is invalid.");
                }

                _callbacks.Clipboard!.LocalFileRequest(
                    new RdpNativeClipboardLocalFileRequest(
                        (RdpNativeClipboardContentsKind)value.Flags,
                        value.StreamId,
                        value.ListIndex,
                        value.Generation,
                        value.Offset,
                        value.Length));
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        internal void OnClipboardRemoteFileContents(IntPtr user, IntPtr chunk)
        {
            using var scope = RdpCallbackContext.Enter();
            try
            {
                ValidateUser(user);
                if (chunk == IntPtr.Zero)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file response is missing.");
                }

                var value = Marshal.PtrToStructure<RemoteRdpClipboardRemoteFileChunkV1>(chunk);
                if (value.Size < RemoteRdpClipboardRemoteFileChunkV1.FixedSize ||
                    value.StreamId == 0 ||
                    value.Generation == 0 ||
                    value.ListIndex >= RdpNativeConstants.MaxClipboardFileCount ||
                    value.DataLength > RdpNativeConstants.MaxClipboardRangeBytes ||
                    (value.DataLength > 0 && value.Data == IntPtr.Zero))
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file response is invalid.");
                }

                var data = value.Status == (int)RdpNativeStatus.Ok &&
                    value.DataLength > 0
                    ? ReadBytes(value.Data, value.DataLength)
                    : [];
                _callbacks.Clipboard!.RemoteFileContents(
                    new RdpNativeClipboardRemoteFileChunk(
                        value.Status,
                        value.Generation,
                        value.StreamId,
                        value.ListIndex,
                        value.Offset,
                        value.FileSize,
                        data));
            }
            catch (Exception exception)
            {
                ReportFault(exception);
            }
        }

        private static RdpNativeClipboardText ReadClipboardText(
            ulong generation,
            IntPtr text,
            nuint length)
        {
            if (length > RdpNativeConstants.MaxClipboardTextBytes ||
                (length > 0 && text == IntPtr.Zero))
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP clipboard text payload is invalid.");
            }

            if (length == 0)
            {
                return new RdpNativeClipboardText(generation, string.Empty, (int)RdpNativeStatus.Ok);
            }

            try
            {
                var bytes = ReadBytes(text, length);
                var value = new UTF8Encoding(false, true).GetString(bytes);
                if (value.Contains('\0', StringComparison.Ordinal))
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard text contains an embedded NUL.");
                }

                return new RdpNativeClipboardText(generation, value, (int)RdpNativeStatus.Ok);
            }
            catch (DecoderFallbackException exception)
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP clipboard text is not valid UTF-8.",
                    innerException: exception);
            }
        }

        private static RdpNativeClipboardFileList ReadClipboardFiles(
            ulong generation,
            IntPtr files,
            uint fileCount)
        {
            if (fileCount > RdpNativeConstants.MaxClipboardFileCount ||
                (fileCount > 0 && files == IntPtr.Zero))
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP clipboard file list is invalid.");
            }

            var count = checked((int)fileCount);
            var entries = new RdpNativeClipboardFile[count];
            var size = Marshal.SizeOf<RemoteRdpClipboardFileV1>();
            for (var index = 0; index < count; index++)
            {
                var address = IntPtr.Add(files, checked(index * size));
                var value = Marshal.PtrToStructure<RemoteRdpClipboardFileV1>(address);
                if (value.Size < RemoteRdpClipboardFileV1.FixedSize ||
                    value.ListIndex != (uint)index ||
                    value.Reserved != 0 ||
                    (value.Flags & ~(RdpNativeConstants.ClipboardFileDirectory |
                                     RdpNativeConstants.ClipboardFileSizeKnown)) != 0 ||
                    value.NameLength == 0 ||
                    value.NameLength > (nuint)(RdpNativeConstants.MaxClipboardNameChars * 4) ||
                    value.Name == IntPtr.Zero)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file entry is invalid.");
                }

                var directory =
                    (value.Flags & RdpNativeConstants.ClipboardFileDirectory) != 0;
                var sizeKnown =
                    (value.Flags & RdpNativeConstants.ClipboardFileSizeKnown) != 0;
                if ((directory && value.FileSize != 0) ||
                    (!directory &&
                     ((sizeKnown &&
                       value.FileSize >= RdpNativeConstants.MaxClipboardFileBytes) ||
                      (!sizeKnown && value.FileSize != 0))))
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file metadata is invalid.");
                }

                string name;
                try
                {
                    name = new UTF8Encoding(false, true).GetString(
                        ReadBytes(value.Name, value.NameLength));
                }
                catch (DecoderFallbackException exception)
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file name is not valid UTF-8.",
                        innerException: exception);
                }

                if (string.IsNullOrEmpty(name) ||
                    name.Length >= RdpNativeConstants.MaxClipboardNameChars ||
                    name.Contains('\0', StringComparison.Ordinal))
                {
                    throw new RdpBridgeException(
                        RdpBridgeFailureKind.Callback,
                        "The native RDP clipboard file name is invalid.");
                }

                entries[index] = new RdpNativeClipboardFile(
                    value.ListIndex,
                    value.Flags,
                    value.FileSize,
                    name);
            }

            return new RdpNativeClipboardFileList(
                generation,
                entries,
                (int)RdpNativeStatus.Ok);
        }

        private static byte[] ReadBytes(IntPtr source, nuint length)
        {
            var count = checked((int)length);
            var bytes = new byte[count];
            if (count > 0)
            {
                Marshal.Copy(source, bytes, 0, count);
            }

            return bytes;
        }

        private void ValidateUser(IntPtr user)
        {
            if (user == IntPtr.Zero || user != GCHandle.ToIntPtr(_user))
            {
                throw new RdpBridgeException(
                    RdpBridgeFailureKind.Callback,
                    "The native RDP bridge returned an invalid callback context.");
            }
        }

        private void ReportFault(Exception exception)
        {
            lock (_faultGate)
            {
                _firstFault ??= exception;
            }

            try
            {
                _callbacks.CallbackFault(exception);
            }
            catch (Exception notificationFailure)
            {
                lock (_faultGate)
                {
                    _faultNotificationFailure ??= notificationFailure;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _resolveCertificate = null;
            if (_user.IsAllocated)
            {
                _user.Free();
            }

            GC.KeepAlive(_status);
            GC.KeepAlive(_frame);
            GC.KeepAlive(_certificate);
            GC.KeepAlive(_clipboardState);
            GC.KeepAlive(_clipboardPublication);
            GC.KeepAlive(_clipboardText);
            GC.KeepAlive(_clipboardFiles);
            GC.KeepAlive(_clipboardLocalFileRequest);
            GC.KeepAlive(_clipboardRemoteFileContents);
        }
    }

    private sealed class NativeRdpSession : IRdpNativeSession
    {
        private readonly IntPtr _handle;
        private readonly CallbackRegistration _registration;
        private readonly NativeLibraryLifetime.Lease _libraryLease;
        private readonly RemoteRdpSessionStartDelegate _start;
        private readonly RemoteRdpSessionCancelDelegate _cancel;
        private readonly RemoteRdpSessionResolveCertificateDelegate _resolveCertificate;
        private readonly RemoteRdpSessionCopyFrameDelegate _copyFrame;
        private readonly RemoteRdpSessionQueueInputDelegate _queueInput;
        private readonly RemoteRdpSessionClipboardGetGenerationDelegate _clipboardGetGeneration;
        private readonly RemoteRdpSessionClipboardPublishTextDelegate _clipboardPublishText;
        private readonly RemoteRdpSessionClipboardPublishFilesDelegate _clipboardPublishFiles;
        private readonly RemoteRdpSessionClipboardRequestRemoteFileDelegate
            _clipboardRequestRemoteFile;
        private readonly RemoteRdpSessionClipboardRespondLocalFileDelegate
            _clipboardRespondLocalFile;
        private readonly RemoteRdpSessionClipboardCancelFileContentsDelegate
            _clipboardCancelFileContents;
        private readonly RemoteRdpSessionFreeDelegate _free;
        private readonly object _freeGate = new();
        private bool _freed;

        internal NativeRdpSession(
            IntPtr handle,
            CallbackRegistration registration,
            NativeLibraryLifetime.Lease libraryLease,
            RemoteRdpSessionStartDelegate start,
            RemoteRdpSessionCancelDelegate cancel,
            RemoteRdpSessionResolveCertificateDelegate resolveCertificate,
            RemoteRdpSessionCopyFrameDelegate copyFrame,
            RemoteRdpSessionQueueInputDelegate queueInput,
            RemoteRdpSessionClipboardGetGenerationDelegate clipboardGetGeneration,
            RemoteRdpSessionClipboardPublishTextDelegate clipboardPublishText,
            RemoteRdpSessionClipboardPublishFilesDelegate clipboardPublishFiles,
            RemoteRdpSessionClipboardRequestRemoteFileDelegate clipboardRequestRemoteFile,
            RemoteRdpSessionClipboardRespondLocalFileDelegate clipboardRespondLocalFile,
            RemoteRdpSessionClipboardCancelFileContentsDelegate clipboardCancelFileContents,
            RemoteRdpSessionFreeDelegate free)
        {
            _handle = handle;
            _registration = registration;
            _libraryLease = libraryLease;
            _start = start;
            _cancel = cancel;
            _resolveCertificate = resolveCertificate;
            _copyFrame = copyFrame;
            _queueInput = queueInput;
            _clipboardGetGeneration = clipboardGetGeneration;
            _clipboardPublishText = clipboardPublishText;
            _clipboardPublishFiles = clipboardPublishFiles;
            _clipboardRequestRemoteFile = clipboardRequestRemoteFile;
            _clipboardRespondLocalFile = clipboardRespondLocalFile;
            _clipboardCancelFileContents = clipboardCancelFileContents;
            _free = free;
        }

        public RdpNativeStatus Start()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            return (RdpNativeStatus)_start(_handle);
        }

        public RdpNativeStatus Cancel(RdpCancelReason reason)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            if (reason == RdpCancelReason.None)
            {
                return RdpNativeStatus.InvalidArgument;
            }

            return (RdpNativeStatus)_cancel(_handle, (uint)reason);
        }

        public RdpNativeStatus CopyFrame(
            RdpNativeRect region,
            Span<byte> destination,
            int destinationStride)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            if (destinationStride <= 0)
            {
                return RdpNativeStatus.InvalidArgument;
            }

            var rect = new RemoteRdpRectV1
            {
                Size = RemoteRdpRectV1.FixedSize,
                X = (uint)region.X,
                Y = (uint)region.Y,
                Width = (uint)region.Width,
                Height = (uint)region.Height
            };

            unsafe
            {
                fixed (byte* pointer = destination)
                {
                    return (RdpNativeStatus)_copyFrame(
                        _handle,
                        ref rect,
                        (IntPtr)pointer,
                        (nuint)destination.Length,
                        (uint)destinationStride);
                }
            }
        }

        public RdpNativeStatus QueueInput(RdpNativeInputEvent input)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            var native = new RemoteRdpInputEventV1
            {
                Size = RemoteRdpInputEventV1.FixedSize,
                Type = (uint)input.Type,
                Flags = input.Flags,
                Code = (uint)input.Code,
                X = (uint)input.X,
                Y = (uint)input.Y
            };

            return (RdpNativeStatus)_queueInput(_handle, ref native);
        }

        public RdpNativeStatus ClipboardGetGeneration(out ulong generation)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            return (RdpNativeStatus)_clipboardGetGeneration(_handle, out generation);
        }

        public unsafe RdpNativeStatus ClipboardPublishText(
            ReadOnlySpan<byte> text,
            out ulong revision)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            revision = 0;
            fixed (byte* pointer = text)
            {
                var slice = new RemoteRdpUtf8SliceV1
                {
                    Data = (IntPtr)pointer,
                    Length = (nuint)text.Length
                };
                return (RdpNativeStatus)_clipboardPublishText(_handle, ref slice, out revision);
            }
        }

        public RdpNativeStatus ClipboardPublishFiles(
            IReadOnlyList<RdpNativeClipboardPublishFile> files,
            out ulong revision)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            revision = 0;
            ArgumentNullException.ThrowIfNull(files);
            if (files.Count == 0 || files.Count > RdpNativeConstants.MaxClipboardFileCount)
            {
                return RdpNativeStatus.InvalidArgument;
            }

            var buffers = new RdpNativeBuffer[files.Count];
            try
            {
                for (var index = 0; index < files.Count; index++)
                {
                    buffers[index] = RdpNativeBuffer.FromUtf8(files[index].Name);
                }

                var nativeFiles = new RemoteRdpClipboardPublishFileV1[files.Count];
                for (var index = 0; index < files.Count; index++)
                {
                    nativeFiles[index] = new RemoteRdpClipboardPublishFileV1
                    {
                        Size = RemoteRdpClipboardPublishFileV1.FixedSize,
                        Flags = files[index].Flags,
                        FileSize = files[index].FileSize,
                        Name = buffers[index].Pointer,
                        NameLength = (nuint)buffers[index].Length
                    };
                }

                unsafe
                {
                    fixed (RemoteRdpClipboardPublishFileV1* pointer = nativeFiles)
                    {
                        return (RdpNativeStatus)_clipboardPublishFiles(
                            _handle,
                            (IntPtr)pointer,
                            (uint)files.Count,
                            out revision);
                    }
                }
            }
            finally
            {
                foreach (var buffer in buffers)
                {
                    buffer?.Dispose();
                }
            }
        }

        public RdpNativeStatus ClipboardRequestRemoteFile(
            RdpNativeClipboardLocalFileRequest request)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            var native = new RemoteRdpClipboardFileContentsRequestV1
            {
                Size = RemoteRdpClipboardFileContentsRequestV1.FixedSize,
                Flags = (uint)request.Kind,
                StreamId = request.StreamId,
                ListIndex = request.ListIndex,
                Generation = request.Generation,
                Offset = request.Offset,
                Length = request.Length,
                Reserved = 0
            };
            return (RdpNativeStatus)_clipboardRequestRemoteFile(_handle, ref native);
        }

        public unsafe RdpNativeStatus ClipboardRespondLocalFile(
            RdpNativeClipboardLocalFileResponse response)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            fixed (byte* pointer = response.Data.Span)
            {
                var native = new RemoteRdpClipboardLocalFileResponseV1
                {
                    Size = RemoteRdpClipboardLocalFileResponseV1.FixedSize,
                    Status = (int)response.Status,
                    Generation = response.Generation,
                    StreamId = response.StreamId,
                    Reserved = 0,
                    FileSize = response.FileSize,
                    Data = (IntPtr)pointer,
                    DataLength = (nuint)response.Data.Length
                };
                return (RdpNativeStatus)_clipboardRespondLocalFile(_handle, ref native);
            }
        }

        public RdpNativeStatus ClipboardCancelFileContents(
            RdpNativeClipboardCancelRequest request)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _freed), this);
            var native = new RemoteRdpClipboardCancelV1
            {
                Size = RemoteRdpClipboardCancelV1.FixedSize,
                Flags = request.Flags,
                Generation = request.Generation,
                StreamId = request.StreamId,
                Reserved = 0
            };
            return (RdpNativeStatus)_clipboardCancelFileContents(_handle, ref native);
        }

        public RdpNativeStatus Free()
        {
            lock (_freeGate)
            {
                if (_freed)
                {
                    return RdpNativeStatus.Ok;
                }

                var status = (RdpNativeStatus)_free(_handle);
                if (status != RdpNativeStatus.Ok)
                {
                    return status;
                }

                Volatile.Write(ref _freed, true);
                try
                {
                    _registration.Dispose();
                }
                finally
                {
                    _libraryLease.Dispose();
                }

                return status;
            }
        }

        internal RdpNativeStatus ResolveCertificate(ulong requestId, uint decision)
        {
            return Volatile.Read(ref _freed)
                ? RdpNativeStatus.InvalidState
                : (RdpNativeStatus)_resolveCertificate(_handle, requestId, decision);
        }
    }
}
