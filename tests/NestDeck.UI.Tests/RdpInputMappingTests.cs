using Avalonia;
using Avalonia.Input;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Rdp;
using NestDeck.Models.Sessions;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class RdpInputMappingTests
{
    [TestMethod]
    public void KeyboardMapping_UsesSetOneCodesAndExtendedFlags()
    {
        Assert.IsTrue(RdpInputMapping.TryMapKeyboard(
            PhysicalKey.A,
            release: false,
            out var letter));
        Assert.AreEqual(0x1E, letter.Code);
        Assert.AreEqual(
            RdpKeyboardFlags.None,
            (RdpKeyboardFlags)letter.Flags);

        Assert.IsTrue(RdpInputMapping.TryMapKeyboard(
            PhysicalKey.Delete,
            release: true,
            out var delete));
        Assert.AreEqual(0x53, delete.Code);
        Assert.AreEqual(
            RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release,
            (RdpKeyboardFlags)delete.Flags);

        Assert.IsTrue(RdpInputMapping.TryMapKeyboard(
            PhysicalKey.ArrowUp,
            release: false,
            out var arrow));
        Assert.AreEqual(0x48, arrow.Code);
        Assert.AreEqual(
            RdpKeyboardFlags.Extended,
            (RdpKeyboardFlags)arrow.Flags);
    }

    [TestMethod]
    public void PointerMapping_FillsViewportWithIndependentAxisScales()
    {
        var viewport = new Size(1000, 600);

        Assert.IsTrue(RdpInputMapping.TryMapPointer(
            new Point(0, 0),
            viewport,
            800,
            800,
            out var topLeftX,
            out var topLeftY));
        Assert.AreEqual(0, topLeftX);
        Assert.AreEqual(0, topLeftY);

        Assert.IsTrue(RdpInputMapping.TryMapPointer(
            new Point(500, 300),
            viewport,
            800,
            800,
            out var centerX,
            out var centerY));
        Assert.AreEqual(400, centerX);
        Assert.AreEqual(400, centerY);

        Assert.IsTrue(RdpInputMapping.TryMapPointer(
            new Point(999.9, 599.9),
            viewport,
            800,
            800,
            out var bottomRightX,
            out var bottomRightY));
        Assert.AreEqual(799, bottomRightX);
        Assert.AreEqual(799, bottomRightY);

        Assert.IsFalse(RdpInputMapping.TryMapPointer(
            new Point(1000, 300),
            viewport,
            800,
            800,
            out _,
            out _));
        Assert.IsFalse(RdpInputMapping.TryMapPointer(new Point(-1, 10), viewport, 800, 800, out _, out _));
        Assert.IsFalse(RdpInputMapping.TryMapPointer(new Point(100, 600), viewport, 800, 800, out _, out _));
    }

    [TestMethod]
    public void ShortcutMapping_ReleasesKeysInReverseOrder()
    {
        foreach (var (shortcut, modifier, key, flags) in new[]
        {
            (RdpShortcut.ControlEscape, 0x1D, 0x01, RdpKeyboardFlags.None),
            (RdpShortcut.AltTab, 0x38, 0x0F, RdpKeyboardFlags.None),
            (RdpShortcut.WindowsLock, 0x5B, 0x26, RdpKeyboardFlags.Extended),
        })
        {
            var sequence = RdpInputMapping.CreateShortcut(shortcut);
            Assert.AreEqual(4, sequence.Length);
            AssertKeyboard(sequence[0], (ushort)modifier, flags);
            AssertKeyboard(sequence[1], (ushort)key, RdpKeyboardFlags.None);
            AssertKeyboard(sequence[2], (ushort)key, RdpKeyboardFlags.Release);
            AssertKeyboard(sequence[3], (ushort)modifier, flags | RdpKeyboardFlags.Release);
        }
    }

    [TestMethod]
    public void WheelMapping_UsesSignedVerticalAndHorizontalFlags()
    {
        AssertWheel(
            RdpInputMapping.BuildWheelFlags(
                horizontal: false,
                delta: 1),
            RdpMouseFlags.Wheel,
            120);
        AssertWheel(
            RdpInputMapping.BuildWheelFlags(
                horizontal: false,
                delta: -1),
            RdpMouseFlags.Wheel | RdpMouseFlags.WheelNegative,
            120);
        AssertWheel(
            RdpInputMapping.BuildWheelFlags(
                horizontal: true,
                delta: 0.25),
            RdpMouseFlags.HorizontalWheel,
            30);
        Assert.AreEqual(
            RdpMouseFlags.None,
            RdpInputMapping.BuildWheelFlags(
                horizontal: false,
                delta: 0));
    }

    [TestMethod]
    public void SecureAttentionSequence_UsesExpectedScancodeOrder()
    {
        var sequence = RdpInputMapping.CreateSecureAttentionSequence();

        Assert.AreEqual(6, sequence.Length);
        AssertKeyboard(sequence[0], 0x1D, RdpKeyboardFlags.None);
        AssertKeyboard(sequence[1], 0x38, RdpKeyboardFlags.None);
        AssertKeyboard(sequence[2], 0x53, RdpKeyboardFlags.Extended);
        AssertKeyboard(
            sequence[3],
            0x53,
            RdpKeyboardFlags.Extended | RdpKeyboardFlags.Release);
        AssertKeyboard(sequence[4], 0x38, RdpKeyboardFlags.Release);
        AssertKeyboard(sequence[5], 0x1D, RdpKeyboardFlags.Release);
    }

    [TestMethod]
    public void HookMapping_MapsExtendedDeleteAndRejectsPause()
    {
        Assert.IsTrue(RdpInputMapping.TryMapHookKeyboard(
            0x2E,
            0x53,
            0x01,
            out var key,
            out var delete));
        Assert.AreEqual(PhysicalKey.Delete, key);
        AssertKeyboard(
            delete,
            0x53,
            RdpKeyboardFlags.Extended);

        Assert.IsTrue(RdpInputMapping.TryMapHookKeyboard(
            0xA2,
            0x1D,
            0x00,
            out key,
            out var control));
        Assert.AreEqual(PhysicalKey.ControlLeft, key);
        AssertKeyboard(control, 0x1D, RdpKeyboardFlags.None);

        Assert.IsFalse(RdpInputMapping.TryMapHookKeyboard(
            0x13,
            0x45,
            0x00,
            out _,
            out _));

        Assert.IsFalse(RdpInputMapping.TryMapHookKeyboard(
            0x2E,
            0x153,
            0x01,
            out _,
            out _));
    }

    private static void AssertKeyboard(
        RdpInputEvent input,
        ushort code,
        RdpKeyboardFlags flags)
    {
        Assert.AreEqual(RdpInputType.Keyboard, input.Type);
        Assert.AreEqual(code, input.Code);
        Assert.AreEqual(flags, (RdpKeyboardFlags)input.Flags);
    }

    private static void AssertWheel(
        RdpMouseFlags flags,
        RdpMouseFlags expectedDirection,
        int expectedAmount)
    {
        Assert.AreEqual(
            expectedDirection,
            flags &
            (RdpMouseFlags.Wheel |
             RdpMouseFlags.HorizontalWheel |
             RdpMouseFlags.WheelNegative));
        Assert.AreEqual(
            expectedAmount,
            (int)flags &
            (int)RdpMouseFlags.WheelRotationMask & 0xFF);
    }
}
