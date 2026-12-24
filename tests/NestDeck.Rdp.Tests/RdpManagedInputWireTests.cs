using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Protocols.Rdp.Input;

namespace NestDeck.Rdp.Tests;

[TestClass]
public sealed class RdpManagedInputWireTests
{
    [TestMethod]
    public void Synchronize_EncodesToggleFlagsInEventHeader()
    {
        CollectionAssert.AreEqual(
            new byte[] { 0x04, 0x03, 0x66 },
            FastPathInput.Synchronize(0x6));
    }

    [TestMethod]
    public void Synchronize_RejectsTogglesAboveFourBits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FastPathInput.Synchronize(0x10));
    }

    [TestMethod]
    public void ExtendedMouse_EncodesMouseXEvent()
    {
        CollectionAssert.AreEqual(
            new byte[] { 0x04, 0x09, 0x40, 0x01, 0x80, 0x34, 0x12, 0xCD, 0xAB },
            FastPathInput.ExtendedMouse(0x8001, 0x1234, 0xABCD));
    }

    [TestMethod]
    public void Unicode_EncodesPressAndRelease()
    {
        CollectionAssert.AreEqual(
            new byte[] { 0x04, 0x05, 0x80, 0x2D, 0x4E },
            FastPathInput.Unicode(0x4E2D, down: true));
        CollectionAssert.AreEqual(
            new byte[] { 0x04, 0x05, 0x81, 0x2D, 0x4E },
            FastPathInput.Unicode(0x4E2D, down: false));
    }

    [TestMethod]
    public void Scancode_EncodesExtended1Flag()
    {
        CollectionAssert.AreEqual(
            new byte[] { 0x04, 0x04, 0x04, 0x45 },
            FastPathInput.Scancode(0x245, down: true));
        CollectionAssert.AreEqual(
            new byte[] { 0x04, 0x04, 0x05, 0x45 },
            FastPathInput.Scancode(0x245, down: false));
    }
}
