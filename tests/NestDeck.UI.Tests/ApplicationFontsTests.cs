using System.Globalization;
using Avalonia.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Platform;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class ApplicationFontsTests
{
    [TestMethod]
    public void CjkFallback_UsesInstalledSansSerifWithoutReplacingOtherScripts()
    {
        var options = ApplicationFonts.CreateOptions(["Microsoft YaHei", "等线"], windows: true);
        var fallback = options.FontFallbacks!.Single();
        Assert.AreEqual("等线", fallback.FontFamily.Name);
        Assert.IsTrue(fallback.UnicodeRange.IsInRange('中'));
        Assert.IsTrue(fallback.UnicodeRange.IsInRange('。'));
        Assert.IsTrue(fallback.UnicodeRange.IsInRange('Ａ'));
        Assert.IsFalse(fallback.UnicodeRange.IsInRange('A'));
        Assert.IsFalse(fallback.UnicodeRange.IsInRange(0x1F600));
        Assert.IsNull(ApplicationFonts.CreateOptions(["Arial"], windows: true).FontFallbacks);
        Assert.IsNull(ApplicationFonts.CreateOptions(["DengXian"], windows: false).FontFallbacks);
    }

    [TestMethod]
    public Task InstalledFallback_ResolvesChineseAndLeavesLatinRequestedTypeface()
    {
        return UiTestRunner.RunAsync(() =>
        {
            var manager = FontManager.Current;
            var configured = ApplicationFonts.CreateOptions().FontFallbacks?.SingleOrDefault();
            if (configured is null)
            {
                return Task.CompletedTask;
            }

            Assert.IsTrue(manager.TryMatchCharacter('中', FontStyle.Normal, FontWeight.Normal,
                FontStretch.Normal, manager.DefaultFontFamily, CultureInfo.GetCultureInfo("zh-CN"), out var chinese));
            Assert.AreEqual(configured.FontFamily.Name, chinese.FontFamily.Name);
            Assert.IsTrue(manager.TryGetGlyphTypeface(chinese, out var glyphs));
            Assert.IsTrue(glyphs.CharacterToGlyphMap.ContainsGlyph('中'));
            var latin = new Typeface(manager.DefaultFontFamily);
            Assert.IsTrue(manager.TryGetGlyphTypeface(latin, out var latinGlyphs));
            Assert.IsTrue(latinGlyphs.CharacterToGlyphMap.ContainsGlyph('A'));
            return Task.CompletedTask;
        });
    }
}
