using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Remote.Rdp.Native;

namespace Remote.Rdp.Tests;

[TestClass]
public sealed class RdpNativeClipboardCallbackTests
{
    [TestMethod]
    public void ClipboardFiles_AllowsADirectoryWithTheSizeKnownFlagAtZeroBytes()
    {
        var received = new List<RdpNativeClipboardFileList>();
        using var registration = CreateRegistration(received);
        var callbacks = registration.ToNativeClipboard();
        var name = "folder";
        var namePointer = Marshal.StringToCoTaskMemUTF8(name);
        var entryPointer = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpClipboardFileV1>());
        try
        {
            var entry = new RemoteRdpClipboardFileV1
            {
                Size = RemoteRdpClipboardFileV1.FixedSize,
                Flags = RdpNativeConstants.ClipboardFileDirectory |
                    RdpNativeConstants.ClipboardFileSizeKnown,
                ListIndex = 0,
                Reserved = 0,
                FileSize = 0,
                Name = namePointer,
                NameLength = (nuint)Encoding.UTF8.GetByteCount(name)
            };
            Marshal.StructureToPtr(entry, entryPointer, false);

            registration.OnClipboardFiles(
                callbacks.User,
                generation: 9,
                files: entryPointer,
                fileCount: 1,
                status: (int)RdpNativeStatus.Ok);

            Assert.IsNull(registration.FirstFault);
            Assert.AreEqual(1, received.Count);
            Assert.AreEqual(1, received[0].Files.Count);
            Assert.AreEqual(0u, received[0].Files[0].ListIndex);
            Assert.AreEqual(
                RdpNativeConstants.ClipboardFileDirectory |
                    RdpNativeConstants.ClipboardFileSizeKnown,
                received[0].Files[0].Flags);
            Assert.AreEqual(0UL, received[0].Files[0].FileSize);
            Assert.AreEqual("folder", received[0].Files[0].Name);
        }
        finally
        {
            Marshal.FreeHGlobal(entryPointer);
            Marshal.FreeCoTaskMem(namePointer);
        }
    }

    [TestMethod]
    public void LocalFileRequest_AllowsZeroStreamIdForRange()
    {
        var received = new List<RdpNativeClipboardLocalFileRequest>();
        using var registration = CreateRegistration([], received);
        var callbacks = registration.ToNativeClipboard();
        var pointer = Marshal.AllocHGlobal(
            Marshal.SizeOf<RemoteRdpClipboardFileContentsRequestV1>());
        try
        {
            var value = new RemoteRdpClipboardFileContentsRequestV1
            {
                Size = RemoteRdpClipboardFileContentsRequestV1.FixedSize,
                Flags = RdpNativeConstants.ClipboardContentsRange,
                StreamId = 0,
                ListIndex = 0,
                Generation = 1,
                Offset = 1,
                Length = 2,
                Reserved = 0
            };
            Marshal.StructureToPtr(value, pointer, false);

            registration.OnClipboardLocalFileRequest(callbacks.User, pointer);

            Assert.IsNull(registration.FirstFault);
            Assert.AreEqual(1, received.Count);
            Assert.AreEqual(RdpNativeClipboardContentsKind.Range, received[0].Kind);
            Assert.AreEqual(0u, received[0].StreamId);
            Assert.AreEqual(1UL, received[0].Offset);
            Assert.AreEqual(2u, received[0].Length);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    private static NativeRdpBridge.CallbackRegistration CreateRegistration(
        List<RdpNativeClipboardFileList> received,
        List<RdpNativeClipboardLocalFileRequest>? localFileRequests = null)
    {
        return new NativeRdpBridge.CallbackRegistration(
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
                    received.Add,
                    request => localFileRequests?.Add(request),
                    _ => { },
                    _ => { })
            });
    }
}
