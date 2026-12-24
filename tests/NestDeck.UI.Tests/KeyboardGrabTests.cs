using System.Runtime.Versioning;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Platform;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class KeyboardGrabTests
{
    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void InterceptorException_IsReportedWithoutEscaping()
    {
        using var grab = new WindowsKeyboardGrab();
        KeyboardGrabFailureEventArgs? failure = null;
        grab.Faulted += (_, args) => failure = args;
        grab.Interceptor = (_, _, _, _) =>
            throw new InvalidOperationException("test failure");

        Assert.IsFalse(grab.TryProcessKeyboardEvent(
            0x41,
            0x1E,
            0));
        Assert.IsNotNull(failure);
        StringAssert.Contains(
            failure.Message,
            nameof(InvalidOperationException));
        Assert.AreEqual(grab.LastError, failure.Message);

        Assert.IsTrue(grab.TryAttach(new IntPtr(1), out var attachError));
        Assert.IsNull(attachError);
        Assert.IsNull(grab.LastError);
    }

    [TestMethod]
    [SupportedOSPlatform("windows")]
    public void InvalidHookKeys_AreNotCaptured()
    {
        using var grab = new WindowsKeyboardGrab();
        var calls = 0;
        grab.Interceptor = (_, _, _, _) =>
        {
            calls++;
            return true;
        };

        Assert.IsFalse(grab.TryProcessKeyboardEvent(
            0x41,
            0x1E,
            0x10));
        Assert.IsFalse(grab.TryProcessKeyboardEvent(
            0x41,
            0x100,
            0));
        Assert.IsFalse(grab.TryProcessKeyboardEvent(
            0x41,
            0,
            0));
        Assert.AreEqual(0, calls);
        Assert.IsNull(grab.LastError);

        Assert.IsTrue(grab.TryProcessKeyboardEvent(
            0x41,
            0x1E,
            0));
        Assert.AreEqual(1, calls);
    }
}
