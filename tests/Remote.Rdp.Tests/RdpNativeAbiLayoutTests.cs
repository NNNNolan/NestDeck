using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp.Native;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpNativeAbiLayoutTests
{
    [TestMethod]
    public void Structures_MatchWindowsX64AbiV1()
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
    }

    [TestMethod]
    public void Structures_ExposeFrozenFieldOffsets()
    {
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Host)).ToInt32());
        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Username)).ToInt32());
        Assert.AreEqual(56, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Credential)).ToInt32());
        Assert.AreEqual(72, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.Domain)).ToInt32());
        Assert.AreEqual(88, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayHost)).ToInt32());
        Assert.AreEqual(104, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayUsername)).ToInt32());
        Assert.AreEqual(120, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayCredential)).ToInt32());
        Assert.AreEqual(136, Marshal.OffsetOf<RemoteRdpSessionConfigV1>(nameof(RemoteRdpSessionConfigV1.GatewayDomain)).ToInt32());

        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.FreeRdpErrorName)).ToInt32());
        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.FreeRdpErrorCategory)).ToInt32());
        Assert.AreEqual(48, Marshal.OffsetOf<RemoteRdpStatusEventV1>(nameof(RemoteRdpStatusEventV1.Detail)).ToInt32());

        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Generation)).ToInt32());
        Assert.AreEqual(48, Marshal.OffsetOf<RemoteRdpFrameInfoV1>(nameof(RemoteRdpFrameInfoV1.Serial)).ToInt32());
        Assert.AreEqual(4, Marshal.OffsetOf<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.X)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.Y)).ToInt32());
        Assert.AreEqual(12, Marshal.OffsetOf<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.Width)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<RemoteRdpRectV1>(nameof(RemoteRdpRectV1.Height)).ToInt32());

        Assert.AreEqual(8, Marshal.OffsetOf<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.User)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.Status)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.Frame)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpCallbacksV1>(nameof(RemoteRdpCallbacksV1.Certificate)).ToInt32());

        Assert.AreEqual(8, Marshal.OffsetOf<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.User)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.State)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.Publication)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.Text)).ToInt32());
        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.Files)).ToInt32());
        Assert.AreEqual(48, Marshal.OffsetOf<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.LocalFileRequest)).ToInt32());
        Assert.AreEqual(56, Marshal.OffsetOf<RemoteRdpClipboardCallbacksV1>(nameof(RemoteRdpClipboardCallbacksV1.RemoteFileContents)).ToInt32());

        Assert.AreEqual(16, Marshal.OffsetOf<RemoteRdpClipboardFileV1>(nameof(RemoteRdpClipboardFileV1.FileSize)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpClipboardFileV1>(nameof(RemoteRdpClipboardFileV1.Name)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpClipboardFileV1>(nameof(RemoteRdpClipboardFileV1.NameLength)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<RemoteRdpClipboardPublishFileV1>(nameof(RemoteRdpClipboardPublishFileV1.FileSize)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<RemoteRdpClipboardPublishFileV1>(nameof(RemoteRdpClipboardPublishFileV1.Name)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpClipboardPublishFileV1>(nameof(RemoteRdpClipboardPublishFileV1.NameLength)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<RemoteRdpClipboardFileContentsRequestV1>(nameof(RemoteRdpClipboardFileContentsRequestV1.Generation)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpClipboardFileContentsRequestV1>(nameof(RemoteRdpClipboardFileContentsRequestV1.Offset)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpClipboardFileContentsRequestV1>(nameof(RemoteRdpClipboardFileContentsRequestV1.Length)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.Generation)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.FileSize)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.Data)).ToInt32());
        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpClipboardLocalFileResponseV1>(nameof(RemoteRdpClipboardLocalFileResponseV1.DataLength)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.Generation)).ToInt32());
        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.Offset)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.FileSize)).ToInt32());
        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.Data)).ToInt32());
        Assert.AreEqual(48, Marshal.OffsetOf<RemoteRdpClipboardRemoteFileChunkV1>(nameof(RemoteRdpClipboardRemoteFileChunkV1.DataLength)).ToInt32());
        Assert.AreEqual(8, Marshal.OffsetOf<RemoteRdpClipboardCancelV1>(nameof(RemoteRdpClipboardCancelV1.Generation)).ToInt32());
        Assert.AreEqual(16, Marshal.OffsetOf<RemoteRdpClipboardCancelV1>(nameof(RemoteRdpClipboardCancelV1.StreamId)).ToInt32());

        Assert.AreEqual(24, Marshal.OffsetOf<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.Host)).ToInt32());
        Assert.AreEqual(32, Marshal.OffsetOf<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.CertificateData)).ToInt32());
        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpCertificateRequestV1>(nameof(RemoteRdpCertificateRequestV1.CertificateLength)).ToInt32());
        Assert.AreEqual(40, Marshal.OffsetOf<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.FreeRdpVersion)).ToInt32());
        Assert.AreEqual(72, Marshal.OffsetOf<RemoteRdpVersionInfoV1>(nameof(RemoteRdpVersionInfoV1.WinPrVersion)).ToInt32());
    }

    [TestMethod]
    public void Rect_MatchesTheFiveFieldNativeLayout()
    {
        var rect = new RemoteRdpRectV1
        {
            Size = RemoteRdpRectV1.FixedSize,
            X = 1,
            Y = 2,
            Width = 3,
            Height = 4
        };

        Assert.AreEqual(20u, rect.Size);
        Assert.AreEqual(20, Marshal.SizeOf<RemoteRdpRectV1>());
    }

    [TestMethod]
    public void ExportNames_AreTheExactSeventeenFrozenExports()
    {
        Assert.AreEqual(17, RdpNativeExportNames.All.Length);
        Assert.AreEqual(17, RdpNativeExportNames.All.Distinct(StringComparer.Ordinal).Count());
        CollectionAssert.AreEquivalent(
            new[]
            {
                "remote_rdp_abi_version",
                "remote_rdp_capabilities",
                "remote_rdp_get_version_info",
                "remote_rdp_session_create",
                "remote_rdp_session_start",
                "remote_rdp_session_cancel",
                "remote_rdp_session_resolve_certificate",
                "remote_rdp_session_copy_frame",
                "remote_rdp_session_queue_input",
                "remote_rdp_session_register_clipboard_callbacks",
                "remote_rdp_session_clipboard_get_generation",
                "remote_rdp_session_clipboard_publish_text",
                "remote_rdp_session_clipboard_publish_files",
                "remote_rdp_session_clipboard_request_remote_file",
                "remote_rdp_session_clipboard_respond_local_file",
                "remote_rdp_session_clipboard_cancel_file_contents",
                "remote_rdp_session_free"
            },
            RdpNativeExportNames.All);
    }

    [TestMethod]
    public void NativeDelegates_UseExplicitCdecl()
    {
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
    public void SessionConfig_EnablesNlaAndMapsGatewayIndependently()
    {
        var credential = "桌面-secret"u8.ToArray();
        var gatewayCredential = "gateway-secret"u8.ToArray();
        var request = new RdpNativeCreateRequest(
            "desktop.example.com",
            3389,
            "operator",
            "EXAMPLE",
            credential,
            1920,
            1080,
            new RdpNativeGateway(
                "gateway.example.com",
                443,
                "gateway-user",
                "GW",
                gatewayCredential));
        using var config = new RdpNativeSessionConfig(request);

        Assert.AreEqual(152u, config.Value.Size);
        Assert.AreEqual(1u, config.Value.UseNla);
        Assert.AreEqual((ushort)3389, config.Value.Port);
        Assert.AreEqual((ushort)443, config.Value.GatewayPort);
        CollectionAssert.AreEqual(credential, ReadSlice(config.Value.Credential));
        CollectionAssert.AreEqual(gatewayCredential, ReadSlice(config.Value.GatewayCredential));
        CollectionAssert.AreEqual("desktop.example.com"u8.ToArray(), ReadSlice(config.Value.Host));
        CollectionAssert.AreEqual("gateway-user"u8.ToArray(), ReadSlice(config.Value.GatewayUsername));
    }

    [TestMethod]
    public void NativeBuffer_ClearZerosBytesBeforeRelease()
    {
        using var buffer = RdpNativeBuffer.FromBytes("top-secret"u8);

        CollectionAssert.AreEqual("top-secret"u8.ToArray(), buffer.GetSpan().ToArray());
        buffer.Clear();
        Assert.IsTrue(buffer.GetSpan().ToArray().All(value => value == 0));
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
