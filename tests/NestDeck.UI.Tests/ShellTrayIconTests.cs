using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Platform;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class ShellTrayIconTests
{
    [TestMethod]
    public void ActivationClassification_ExcludesSingleClickNotifications()
    {
        Assert.IsTrue(ShellTrayIcon.IsActivationNotification(0x0401));
        Assert.IsTrue(ShellTrayIcon.IsActivationNotification(0x0203));
        Assert.IsFalse(ShellTrayIcon.IsActivationNotification(0x0400));
        Assert.IsFalse(ShellTrayIcon.IsActivationNotification(0x0202));
        Assert.IsFalse(ShellTrayIcon.IsActivationNotification(0x007B));
    }
}
