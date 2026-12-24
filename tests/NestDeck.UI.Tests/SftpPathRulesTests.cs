using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Files;
using NestDeck.Models.Sftp;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpPathRulesTests
{
    [TestMethod]
    public void ResolveTyped_Posix_ResolvesRelativeSegments()
    {
        Assert.AreEqual(
            "/a/c",
            SftpPathRules.ResolveTyped(
                "/a/b/../c",
                "/a/b",
                "/home/ops",
                FilePathStyle.Posix));
        Assert.AreEqual(
            "/a/b/x",
            SftpPathRules.ResolveTyped(
                "./x",
                "/a/b",
                "/home/ops",
                FilePathStyle.Posix));
    }

    [TestMethod]
    public void ResolveTyped_Posix_ExpandsHome()
    {
        Assert.AreEqual(
            "/home/ops",
            SftpPathRules.ResolveTyped(
                "~",
                "/a",
                "/home/ops",
                FilePathStyle.Posix));
        Assert.AreEqual(
            "/home/ops/docs",
            SftpPathRules.ResolveTyped(
                "~/docs",
                "/a",
                "/home/ops",
                FilePathStyle.Posix));
    }

    [TestMethod]
    public void ResolveTyped_RejectsControlCharacters()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            SftpPathRules.ResolveTyped(
                "/a\nb",
                "/a",
                "/home/ops",
                FilePathStyle.Posix));
        Assert.ThrowsExactly<ArgumentException>(() =>
            SftpPathRules.ResolveTyped(
                "C:\\a\nb",
                "C:\\base",
                "C:\\Users\\ops",
                FilePathStyle.Windows));
    }

    [TestMethod]
    public void ResolveTyped_DriveLetterSelectsWindowsRootOnly()
    {
        Assert.AreEqual(@"D:\", SftpPathRules.ResolveTyped("D:", @"C:\", @"C:\Users\ops", FilePathStyle.Windows));
        Assert.AreEqual(@"D:\", SftpPathRules.ResolveTyped("D:", @"D:\work", @"C:\Users\ops", FilePathStyle.Windows));
        Assert.AreEqual("/tmp/D:", SftpPathRules.ResolveTyped("D:", "/tmp", "/home/ops", FilePathStyle.Posix));
    }

    [TestMethod]
    public void ResolveTyped_Windows_ResolvesRelativeAndHomePaths()
    {
        Assert.AreEqual(
            @"C:\base\sub\file.txt",
            SftpPathRules.ResolveTyped(
                @"sub\file.txt",
                @"C:\base",
                @"C:\Users\ops",
                FilePathStyle.Windows));
        Assert.AreEqual(
            @"C:\",
            SftpPathRules.ResolveTyped(
                "..",
                @"C:\base",
                @"C:\Users\ops",
                FilePathStyle.Windows));
        Assert.AreEqual(
            @"C:\Users\ops\docs",
            SftpPathRules.ResolveTyped(
                @"~\docs",
                @"C:\base",
                @"C:\Users\ops",
                FilePathStyle.Windows));
    }
}
