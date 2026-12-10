using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Core.Hosts;
using Remote.Core.Security;
using Remote.Rdp;
using Remote.Rdp.Native;
using Remote.Rdp.Tests.Fakes;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpNativeBoundaryAcceptanceTests
{
    [TestMethod]
    public void NativeLayout_MatchesWindowsX64AbiV1()
    {
        Assert.AreEqual(16, Marshal.SizeOf<RemoteRdpUtf8SliceV1>());
        Assert.AreEqual(152, Marshal.SizeOf<RemoteRdpSessionConfigV1>());
        Assert.AreEqual(56, Marshal.SizeOf<RemoteRdpStatusEventV1>());
        Assert.AreEqual(56, Marshal.SizeOf<RemoteRdpFrameInfoV1>());
        Assert.AreEqual(20, Marshal.SizeOf<RemoteRdpRectV1>());
        Assert.AreEqual(24, Marshal.SizeOf<RemoteRdpInputEventV1>());
        Assert.AreEqual(48, Marshal.SizeOf<RemoteRdpCertificateRequestV1>());
        Assert.AreEqual(40, Marshal.SizeOf<RemoteRdpCallbacksV1>());
        Assert.AreEqual(64, Marshal.SizeOf<RemoteRdpClipboardCallbacksV1>());
        Assert.AreEqual(40, Marshal.SizeOf<RemoteRdpClipboardFileV1>());
        Assert.AreEqual(32, Marshal.SizeOf<RemoteRdpClipboardPublishFileV1>());
        Assert.AreEqual(40, Marshal.SizeOf<RemoteRdpClipboardFileContentsRequestV1>());
        Assert.AreEqual(48, Marshal.SizeOf<RemoteRdpClipboardLocalFileResponseV1>());
        Assert.AreEqual(56, Marshal.SizeOf<RemoteRdpClipboardRemoteFileChunkV1>());
        Assert.AreEqual(24, Marshal.SizeOf<RemoteRdpClipboardCancelV1>());
        Assert.AreEqual(104, Marshal.SizeOf<RemoteRdpVersionInfoV1>());

        AssertOffset<RemoteRdpUtf8SliceV1>(nameof(RemoteRdpUtf8SliceV1.Data), 0);
        AssertOffset<RemoteRdpUtf8SliceV1>(nameof(RemoteRdpUtf8SliceV1.Length), 8);

        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Size), 0);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.DesktopWidth), 4);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.DesktopHeight), 8);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.UseNla), 12);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Port), 16);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayPort), 18);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Reserved), 20);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Host), 24);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Username), 40);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Credential), 56);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Domain), 72);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayHost), 88);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayUsername), 104);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayCredential), 120);
        AssertOffset<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayDomain), 136);

        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.State), 4);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.CancelReason), 8);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.FreeRdpError), 12);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.Status), 16);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.LogonErrorInfo), 20);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.LogonErrorType), 24);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.FreeRdpErrorName), 32);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.FreeRdpErrorCategory), 40);
        AssertOffset<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.Detail), 48);

        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Width), 4);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Height), 8);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Stride), 12);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Format), 16);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.DirtyX), 20);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.DirtyY), 24);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.DirtyWidth), 28);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.DirtyHeight), 32);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Generation), 40);
        AssertOffset<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Serial), 48);

        AssertOffset<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.Size), 0);
        AssertOffset<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.X), 4);
        AssertOffset<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.Y), 8);
        AssertOffset<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.Width), 12);
        AssertOffset<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.Height), 16);

        AssertOffset<RemoteRdpInputEventV1>(nameof(RemoteRdpInputEventV1.Type), 4);
        AssertOffset<RemoteRdpInputEventV1>(nameof(RemoteRdpInputEventV1.Flags), 8);
        AssertOffset<RemoteRdpInputEventV1>(nameof(RemoteRdpInputEventV1.Code), 12);
        AssertOffset<RemoteRdpInputEventV1>(nameof(RemoteRdpInputEventV1.X), 16);
        AssertOffset<RemoteRdpInputEventV1>(nameof(RemoteRdpInputEventV1.Y), 20);

        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.Kind), 4);
        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.Flags), 8);
        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.Port), 12);
        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.Reserved), 14);
        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.RequestId), 16);
        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.Host), 24);
        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.CertificateData), 32);
        AssertOffset<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.CertificateLength), 40);

        AssertOffset<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.Reserved), 4);
        AssertOffset<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.User), 8);
        AssertOffset<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.Status), 16);
        AssertOffset<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.Frame), 24);
        AssertOffset<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.Certificate), 32);

        AssertOffset<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.User), 8);
        AssertOffset<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.State), 16);
        AssertOffset<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.Publication), 24);
        AssertOffset<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.Text), 32);
        AssertOffset<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.Files), 40);
        AssertOffset<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.LocalFileRequest), 48);
        AssertOffset<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.RemoteFileContents), 56);

        AssertOffset<RemoteRdpClipboardFileV1>(nameof(RemoteRdpClipboardFileV1.FileSize), 16);
        AssertOffset<RemoteRdpClipboardFileV1>(nameof(RemoteRdpClipboardFileV1.Name), 24);
        AssertOffset<RemoteRdpClipboardFileV1>(nameof(RemoteRdpClipboardFileV1.NameLength), 32);
        AssertOffset<RemoteRdpClipboardPublishFileV1>(nameof(RemoteRdpClipboardPublishFileV1.FileSize), 8);
        AssertOffset<RemoteRdpClipboardPublishFileV1>(nameof(RemoteRdpClipboardPublishFileV1.Name), 16);
        AssertOffset<RemoteRdpClipboardPublishFileV1>(nameof(RemoteRdpClipboardPublishFileV1.NameLength), 24);
        AssertOffset<RemoteRdpClipboardFileContentsRequestV1>(nameof(RemoteRdpClipboardFileContentsRequestV1.Generation), 16);
        AssertOffset<RemoteRdpClipboardFileContentsRequestV1>(nameof(RemoteRdpClipboardFileContentsRequestV1.Offset), 24);
        AssertOffset<RemoteRdpClipboardFileContentsRequestV1>(nameof(RemoteRdpClipboardFileContentsRequestV1.Length), 32);
        AssertOffset<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.Generation), 8);
        AssertOffset<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.FileSize), 24);
        AssertOffset<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.Data), 32);
        AssertOffset<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.DataLength), 40);
        AssertOffset<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.Generation), 8);
        AssertOffset<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.Offset), 24);
        AssertOffset<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.FileSize), 32);
        AssertOffset<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.Data), 40);
        AssertOffset<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.DataLength), 48);
        AssertOffset<RemoteRdpClipboardCancelV1>(nameof(RemoteRdpClipboardCancelV1.Generation), 8);
        AssertOffset<RemoteRdpClipboardCancelV1>(nameof(RemoteRdpClipboardCancelV1.StreamId), 16);

        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.AbiVersion), 4);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.FreeRdpMajor), 8);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.FreeRdpMinor), 12);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.FreeRdpRevision), 16);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.WinPrMajor), 20);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.WinPrMinor), 24);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.WinPrRevision), 28);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.Capabilities), 32);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.Reserved), 36);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.FreeRdpVersion), 40);
        AssertOffset<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.WinPrVersion), 72);

        Assert.AreEqual(20u, RemoteRdpRectV1.FixedSize);
        Assert.AreEqual(0u, default(RemoteRdpCertificateRequestV1).Reserved);
        Assert.AreEqual(0u, default(RemoteRdpVersionInfoV1).Reserved);
    }

    [TestMethod]
    public void NativeConstantsEnumsAndFlags_MatchHeaderV1()
    {
        Assert.AreEqual(1u, RdpNativeConstants.AbiVersion);
        Assert.AreEqual(0x0000006Fu, RdpNativeConstants.RequiredCapabilities);
        Assert.AreEqual(3u, RdpNativeConstants.RequiredFreeRdpMajor);
        Assert.AreEqual(34u, RdpNativeConstants.RequiredFreeRdpMinor);
        Assert.AreEqual(1u, RdpNativeConstants.RequiredFreeRdpRevision);
        Assert.AreEqual(3u, RdpNativeConstants.RequiredWinPrMajor);
        Assert.AreEqual(34u, RdpNativeConstants.RequiredWinPrMinor);
        Assert.AreEqual(1u, RdpNativeConstants.RequiredWinPrRevision);
        Assert.AreEqual(1u, RdpNativeConstants.PixelFormatBgra32);
        Assert.AreEqual(8192u, RdpNativeConstants.MaxDimension);
        Assert.AreEqual((nuint)(8192 * 8192 * 4), RdpNativeConstants.MaxFrameBytes);
        Assert.AreEqual(4 * 1024 * 1024, RdpNativeConstants.MaxCertificateBytes);

        CollectionAssert.AreEqual(
            Enumerable.Range(0, 23).ToArray(),
            Enum.GetValues<RdpNativeStatus>().Select(value => (int)value).ToArray());
        CollectionAssert.AreEqual(
            new[] { 1, 2, 3, 4 },
            Enum.GetValues<RdpNativeConnectionState>().Select(value => (int)value).ToArray());
        CollectionAssert.AreEqual(
            new[] { 0, 1, 2, 3 },
            Enum.GetValues<RdpCancelReason>().Select(value => (int)value).ToArray());
        CollectionAssert.AreEqual(
            new[] { 1, 2 },
            Enum.GetValues<RdpCertificateKind>().Select(value => (int)value).ToArray());
        CollectionAssert.AreEqual(
            new[] { 0, 1, 2 },
            Enum.GetValues<RdpNativeCertificateDecision>().Select(value => (int)value).ToArray());
        CollectionAssert.AreEqual(
            new[] { 1, 2, 3, 4, 5, 6 },
            Enum.GetValues<RdpInputType>().Select(value => (int)value).ToArray());
        CollectionAssert.AreEqual(
            Enumerable.Range(0, 11).ToArray(),
            Enum.GetValues<RdpOperationStatus>().Select(value => (int)value).ToArray());

        var values = new (object Value, int Expected)[]
        {
            (RdpNativeStatus.Ok, 0x00),
            (RdpNativeStatus.QueueFull, 0x08),
            (RdpNativeStatus.InvalidState, 0x09),
            (RdpNativeStatus.BlockedInCallback, 0x0B),
            (RdpNativeStatus.InternalError, 0x0F),
            (RdpNativeStatus.Cancelled, 0x10),
            (RdpNativeConnectionState.Connected, 0x01),
            (RdpNativeConnectionState.Cancelled, 0x04),
            (RdpCancelReason.None, 0x00),
            (RdpCancelReason.Shutdown, 0x03),
            (RdpCertificateKind.Unknown, 0x01),
            (RdpCertificateKind.Changed, 0x02),
            (RdpNativeCertificateDecision.Deny, 0x00),
            (RdpNativeCertificateDecision.AcceptOnce, 0x02),
            (RdpInputType.Keyboard, 0x01),
            (RdpInputType.Synchronize, 0x06),
            (RdpCertificateFlags.None, 0x00),
            ((RdpCertificateFlags)0x01, 0x01),
            (RdpCertificateFlags.Gateway, 0x02),
            (RdpCertificateFlags.Redirect, 0x04),
            (RdpCertificateFlags.Mismatch, 0x08),
            (RdpCertificateFlags.Http, 0x10),
            (RdpCertificateFlags.Changed, 0x20),
            (RdpCertificateFlags.MatchLegacySha1, 0x40),
            (RdpCertificateFlags.Pem, 0x80),
            (RdpKeyboardFlags.Extended, 0x0100),
            (RdpKeyboardFlags.Extended1, 0x0200),
            (RdpKeyboardFlags.Down, 0x4000),
            (RdpKeyboardFlags.Release, 0x8000),
            (RdpMouseFlags.WheelNegative, 0x0100),
            (RdpMouseFlags.Wheel, 0x0200),
            (RdpMouseFlags.HorizontalWheel, 0x0400),
            (RdpMouseFlags.Move, 0x0800),
            (RdpMouseFlags.Button1, 0x1000),
            (RdpMouseFlags.Button2, 0x2000),
            (RdpMouseFlags.Button3, 0x4000),
            (RdpMouseFlags.Down, 0x8000),
            (RdpExtendedMouseFlags.Button1, 0x0001),
            (RdpExtendedMouseFlags.Button2, 0x0002),
            (RdpExtendedMouseFlags.Down, 0x8000),
            (RdpToggleFlags.ScrollLock, 0x0001),
            (RdpToggleFlags.NumLock, 0x0002),
            (RdpToggleFlags.CapsLock, 0x0004),
            (RdpToggleFlags.KanaLock, 0x0008)
        };

        foreach (var (value, expected) in values)
        {
            Assert.AreEqual(
                expected,
                Convert.ToInt32(value, CultureInfo.InvariantCulture),
                value.ToString());
        }

        Assert.AreEqual(typeof(int), Enum.GetUnderlyingType(typeof(RdpNativeStatus)));
        Assert.AreEqual(typeof(int), Enum.GetUnderlyingType(typeof(RdpNativeConnectionState)));
        Assert.AreEqual(typeof(int), Enum.GetUnderlyingType(typeof(RdpCancelReason)));
        Assert.AreEqual(typeof(int), Enum.GetUnderlyingType(typeof(RdpCertificateKind)));
        Assert.AreEqual(typeof(int), Enum.GetUnderlyingType(typeof(RdpCertificateFlags)));
        Assert.AreEqual(typeof(ushort), Enum.GetUnderlyingType(typeof(RdpKeyboardFlags)));
        Assert.AreEqual(typeof(ushort), Enum.GetUnderlyingType(typeof(RdpMouseFlags)));
        Assert.AreEqual(typeof(ushort), Enum.GetUnderlyingType(typeof(RdpExtendedMouseFlags)));
        Assert.AreEqual(typeof(ushort), Enum.GetUnderlyingType(typeof(RdpToggleFlags)));
    }

    [TestMethod]
    public void NativeDelegatesAndExports_AreFrozenCdeclAbiV1()
    {
        Assert.AreEqual(17, RdpNativeExportNames.All.Length);
        Assert.AreEqual(17, RdpNativeExportNames.All.Distinct(StringComparer.Ordinal).Count());

        var delegateTypes = typeof(RemoteRdpAbiVersionDelegate).Assembly
            .GetTypes()
            .Where(type =>
                type.Namespace == typeof(RemoteRdpAbiVersionDelegate).Namespace &&
                typeof(Delegate).IsAssignableFrom(type) &&
                type.Name.StartsWith("RemoteRdp", StringComparison.Ordinal))
            .ToArray();

        Assert.AreEqual(26, delegateTypes.Length);
        foreach (var type in delegateTypes)
        {
            var attribute = type.GetCustomAttribute<UnmanagedFunctionPointerAttribute>();
            Assert.IsNotNull(attribute, type.FullName);
            Assert.AreEqual(CallingConvention.Cdecl, attribute.CallingConvention, type.FullName);
        }
    }

    [TestMethod]
    public void NativeConfigAndCallbacks_DefaultToNlaAndKeepReservedZero()
    {
        var plan = new RdpConnectionPlan(
            "desktop.example.com",
            3389,
            "operator",
            "EXAMPLE");
        var credential = "desktop-secret"u8.ToArray();
        using var config = new RdpNativeSessionConfig(
            new RdpNativeCreateRequest(
                plan.Host,
                (ushort)plan.Port,
                plan.Username,
                plan.Domain,
                credential,
                (uint)plan.DesktopWidth,
                (uint)plan.DesktopHeight,
                null));

        Assert.AreEqual(152u, config.Value.Size);
        Assert.AreEqual(1280u, config.Value.DesktopWidth);
        Assert.AreEqual(720u, config.Value.DesktopHeight);
        Assert.AreEqual(1u, config.Value.UseNla);
        Assert.AreEqual((ushort)3389, config.Value.Port);
        Assert.AreEqual((ushort)0, config.Value.GatewayPort);
        Assert.AreEqual(0u, config.Value.Reserved);
        CollectionAssert.AreEqual("desktop.example.com"u8.ToArray(), ReadSlice(config.Value.Host));
        CollectionAssert.AreEqual("operator"u8.ToArray(), ReadSlice(config.Value.Username));
        CollectionAssert.AreEqual(credential, ReadSlice(config.Value.Credential));
        CollectionAssert.AreEqual("EXAMPLE"u8.ToArray(), ReadSlice(config.Value.Domain));
        Assert.AreEqual((nuint)0, config.Value.GatewayHost.Length);
        Assert.AreEqual((nuint)0, config.Value.GatewayCredential.Length);

        var gatewayHost = new string('g', 4096);
        using var gatewayConfig = new RdpNativeSessionConfig(
            new RdpNativeCreateRequest(
                plan.Host,
                (ushort)plan.Port,
                plan.Username,
                plan.Domain,
                credential,
                1920,
                1080,
                new RdpNativeGateway(
                    gatewayHost,
                    443,
                    "gateway-user",
                    "GW",
                    "gateway-secret"u8.ToArray())));

        Assert.AreEqual(1u, gatewayConfig.Value.UseNla);
        Assert.AreEqual(0u, gatewayConfig.Value.Reserved);
        Assert.AreEqual((ushort)443, gatewayConfig.Value.GatewayPort);
        Assert.AreEqual((nuint)4096, gatewayConfig.Value.GatewayHost.Length);
        CollectionAssert.AreEqual(
            Encoding.UTF8.GetBytes(gatewayHost),
            ReadSlice(gatewayConfig.Value.GatewayHost));

        using var registration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ => RdpNativeCertificateDecision.Deny,
                _ => { }));
        var callbacks = registration.ToNative();

        Assert.AreEqual(40u, callbacks.Size);
        Assert.AreEqual(0u, callbacks.Reserved);
        Assert.AreNotEqual(IntPtr.Zero, callbacks.User);
        Assert.AreNotEqual(IntPtr.Zero, callbacks.Status);
        Assert.AreNotEqual(IntPtr.Zero, callbacks.Frame);
        Assert.AreNotEqual(IntPtr.Zero, callbacks.Certificate);

        using var clipboardRegistration = new NativeRdpBridge.CallbackRegistration(
            new RdpNativeCallbacks(
                _ => { },
                _ => { },
                _ => RdpNativeCertificateDecision.Deny,
                _ => { })
            {
                Clipboard = new RdpNativeClipboardCallbacks(
                    _ => { },
                    _ => { },
                    _ => { },
                    _ => { },
                    _ => { },
                    _ => { },
                    _ => { })
            });
        var clipboardCallbacks = clipboardRegistration.ToNativeClipboard();
        Assert.AreEqual(64u, clipboardCallbacks.Size);
        Assert.AreEqual(0u, clipboardCallbacks.Reserved);
        Assert.AreNotEqual(IntPtr.Zero, clipboardCallbacks.User);
        Assert.AreNotEqual(IntPtr.Zero, clipboardCallbacks.State);
        Assert.AreNotEqual(IntPtr.Zero, clipboardCallbacks.Publication);
        Assert.AreNotEqual(IntPtr.Zero, clipboardCallbacks.Text);
        Assert.AreNotEqual(IntPtr.Zero, clipboardCallbacks.Files);
        Assert.AreNotEqual(IntPtr.Zero, clipboardCallbacks.LocalFileRequest);
        Assert.AreNotEqual(IntPtr.Zero, clipboardCallbacks.RemoteFileContents);
    }

    [TestMethod]
    public void Plan_DefaultsAndExplicitDesktopBoundsAreStrict()
    {
        var defaults = new RdpConnectionPlan("desktop.example.com", 3389, "operator");
        var minimum = new RdpConnectionPlan(
            "desktop.example.com",
            3389,
            "operator",
            desktopWidth: 1,
            desktopHeight: 1);
        var maximum = new RdpConnectionPlan(
            "desktop.example.com",
            3389,
            "operator",
            desktopWidth: 8192,
            desktopHeight: 8192);

        Assert.AreEqual(1280, defaults.DesktopWidth);
        Assert.AreEqual(720, defaults.DesktopHeight);
        Assert.AreEqual(1, minimum.DesktopWidth);
        Assert.AreEqual(1, minimum.DesktopHeight);
        Assert.AreEqual(8192, maximum.DesktopWidth);
        Assert.AreEqual(8192, maximum.DesktopHeight);

        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("desktop.example.com", 3389, "operator", desktopWidth: 800));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("desktop.example.com", 3389, "operator", desktopHeight: 600));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan(
                "desktop.example.com",
                3389,
                "operator",
                desktopWidth: 0,
                desktopHeight: 720));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan(
                "desktop.example.com",
                3389,
                "operator",
                desktopWidth: 8193,
                desktopHeight: 720));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan(
                "desktop.example.com",
                3389,
                "operator",
                desktopWidth: 1280,
                desktopHeight: 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan(
                "desktop.example.com",
                3389,
                "operator",
                desktopWidth: 1280,
                desktopHeight: 8193));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("desktop.example.com", 3389, string.Empty));
        Assert.Throws<ArgumentException>(
            () => new RdpGateway("gateway.example.com", 443, string.Empty));
    }

    [TestMethod]
    public void TextRules_EnforceExactUtf8ByteLimitsAndRejectInvalidText()
    {
        var hostAtLimit = new string('h', 4096);
        var multibyteHostAtLimit = new string('中', 1365) + "a";
        var metadataAtLimit = new string('u', 32768);
        var gatewayHostAtLimit = new string('g', 4096);

        var hostPlan = new RdpConnectionPlan(hostAtLimit, 3389, "operator");
        var multibytePlan = new RdpConnectionPlan(multibyteHostAtLimit, 3389, "operator");
        var metadataPlan = new RdpConnectionPlan("desktop.example.com", 3389, metadataAtLimit);
        var gateway = new RdpGateway(gatewayHostAtLimit, 443, "gateway-user");

        Assert.AreEqual(4096, Encoding.UTF8.GetByteCount(hostPlan.Host));
        Assert.AreEqual(4096, Encoding.UTF8.GetByteCount(multibytePlan.Host));
        Assert.AreEqual(32768, Encoding.UTF8.GetByteCount(metadataPlan.Username));
        Assert.AreEqual(4096, Encoding.UTF8.GetByteCount(gateway.Host));

        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan(new string('h', 4097), 3389, "operator"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan(new string('中', 1365) + "ab", 3389, "operator"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("desktop.example.com", 3389, new string('u', 32769)));
        Assert.Throws<ArgumentException>(
            () => new RdpGateway(new string('g', 4097), 443, "gateway-user"));

        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("bad\0host", 3389, "operator"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("desktop.example.com", 3389, "bad\0user"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("desktop.example.com", 3389, "operator", "bad\0domain"));
        Assert.Throws<ArgumentException>(
            () => new RdpGateway("bad\0gateway", 443, "gateway-user"));
        Assert.Throws<ArgumentException>(
            () => new RdpGateway("gateway.example.com", 443, "bad\0user"));
        Assert.Throws<ArgumentException>(
            () => new RdpGateway("gateway.example.com", 443, "gateway-user", "bad\0domain"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("bad\uD800host", 3389, "operator"));
        Assert.Throws<ArgumentException>(
            () => new RdpConnectionPlan("desktop.example.com", 3389, "bad\uDC00user"));
        Assert.Throws<ArgumentException>(
            () => new RdpGateway("bad\uD800gateway", 443, "gateway-user"));
    }

    [TestMethod]
    public void Core_StillAcceptsStoredDesktopSize16384WhileNativePlanCapsAt8192()
    {
        var profile = new HostProfile
        {
            Id = Guid.NewGuid(),
            Name = "Core RDP",
            Address = "desktop.example.com",
            Port = 3389,
            Username = "operator",
            Protocol = ConnectionProtocol.Rdp,
            Revision = 0,
            RdpOptions = new RdpOptions
            {
                DesktopWidth = 16384,
                DesktopHeight = 16384,
                GatewayMode = RdpGatewayMode.Direct
            }
        };

        var normalized = HostProfileRules.NormalizeOrThrow(profile);

        Assert.AreEqual(16384, normalized.RdpOptions.DesktopWidth);
        Assert.AreEqual(16384, normalized.RdpOptions.DesktopHeight);
        Assert.Throws<HostValidationException>(
            () => HostProfileRules.NormalizeOrThrow(
                profile with
                {
                    RdpOptions = profile.RdpOptions with
                    {
                        DesktopWidth = 16385
                    }
                }));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new RdpConnectionPlan(
                "desktop.example.com",
                3389,
                "operator",
                desktopWidth: 8193,
                desktopHeight: 720));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void InvalidSecretUtf8_FailsBeforeCreateWithoutLeakingFragment(bool useGatewaySecret)
    {
        const string fragment = "visible-secret-fragment";
        var invalidSecret = Encoding.UTF8.GetBytes(fragment)
            .Concat(new byte[] { 0xC3, 0x28 })
            .ToArray();
        using var login = useGatewaySecret
            ? SecretMaterial.FromString("login-secret")
            : SecretMaterial.FromUtf8Bytes(invalidSecret);
        using var gatewaySecret = useGatewaySecret
            ? SecretMaterial.FromUtf8Bytes(invalidSecret)
            : null;
        var plan = useGatewaySecret
            ? new RdpConnectionPlan(
                "desktop.example.com",
                3389,
                "operator",
                gateway: new RdpGateway("gateway.example.com", 443, "gateway-user"))
            : new RdpConnectionPlan("desktop.example.com", 3389, "operator");
        var bridge = new FakeRdpNativeBridge();

        var exception = Assert.Throws<ArgumentException>(
            () => new RdpSession(
                plan,
                login,
                gatewaySecret,
                nativeLibraryPath: null,
                bridgeFactory: _ => bridge));

        Assert.IsNull(exception.InnerException);
        Assert.IsFalse(exception.Message.Contains(fragment, StringComparison.Ordinal));
        Assert.IsFalse(exception.ToString().Contains(fragment, StringComparison.Ordinal));
        Assert.AreEqual(1, bridge.PreflightCalls);
        Assert.AreEqual(0, bridge.CreateCalls);
        Assert.AreEqual(1, bridge.DisposeCalls);
    }

    [TestMethod]
    public void NativeBuffer_ClearZerosLiveMemoryAndDisposeDropsPointer()
    {
        var buffer = RdpNativeBuffer.FromBytes("live-secret"u8);
        var livePointer = buffer.Pointer;
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, livePointer);
            Assert.AreEqual("live-secret"u8.Length, buffer.Length);
            CollectionAssert.AreEqual("live-secret"u8.ToArray(), buffer.GetSpan().ToArray());

            buffer.Clear();

            Assert.AreEqual(livePointer, buffer.Pointer);
            Assert.IsTrue(buffer.GetSpan().ToArray().All(value => value == 0));
        }
        finally
        {
            buffer.Dispose();
        }

        Assert.AreEqual(IntPtr.Zero, buffer.Pointer);
        Assert.AreEqual(0, buffer.Length);
        Assert.Throws<ObjectDisposedException>(() =>
        {
            buffer.GetSpan();
        });

        buffer.Dispose();
        Assert.AreEqual(IntPtr.Zero, buffer.Pointer);
    }

    private static void AssertOffset<T>(string fieldName, int expected)
        where T : struct
    {
        Assert.AreEqual(
            expected,
            Marshal.OffsetOf<T>(fieldName).ToInt32(),
            fieldName);
    }

    private static byte[] ReadSlice(RemoteRdpUtf8SliceV1 slice)
    {
        var result = new byte[checked((int)slice.Length)];
        if (result.Length > 0)
        {
            Marshal.Copy(slice.Data, result, 0, result.Length);
        }

        return result;
    }
}
