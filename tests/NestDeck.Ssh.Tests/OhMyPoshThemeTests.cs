using System.Net;
using System.Text;
using NestDeck.Ssh.OhMyPosh;

namespace NestDeck.Ssh.Tests;

[TestClass]
public sealed class OhMyPoshThemeTests
{
    [TestMethod]
    public void Parse_RendersBuiltInThemeFromPublicContext()
    {
        var theme = LoadTheme("simple");
        var rendered = Encoding.UTF8.GetString(theme.Render(
            new OhMyPoshPromptContext("dev-box", "alice", "/work/demo", 1),
            maximumWidth: 120));

        StringAssert.Contains(rendered, "dev-box");
        StringAssert.Contains(rendered, "/work/demo");
        StringAssert.Contains(rendered, "[1]");
        StringAssert.Contains(rendered, "\u001b[");
    }

    [TestMethod]
    public void Parse_PowerlineUsesTemplateSpacingAndEndsAtTheLastVisibleSegment()
    {
        var theme = LoadTheme("powerline");
        var ansi = Encoding.UTF8.GetString(theme.Render(new("1", "root", "/root", 0), maximumWidth: 80));
        var plain = System.Text.RegularExpressions.Regex.Replace(ansi, @"\x1b\[[\d;]*m", string.Empty);

        Assert.AreEqual(" 1 \uE0B0 /root \uE0B0 ", plain);
        Assert.IsFalse(ansi.Contains("48;2;156;56;77", StringComparison.Ordinal),
            "A successful command has no status segment behind the final separator.");
    }

    [TestMethod]
    public void Parse_ResolvesPaletteReferencesInForegroundAndBackground()
    {
        var theme = OhMyPoshTheme.Parse(
            "catppuccin",
            """
            {
              "palette": {
                "ignored": false,
                "os": "#ACB0BE",
                "closer": "p:os",
                "blue": "#89B4FA"
              },
              "blocks": [
                {
                  "segments": [
                    {
                      "type": "text",
                      "style": "powerline",
                      "powerline_symbol": ">",
                      "foreground": "p:blue",
                      "background": "p:closer",
                      "template": "palette"
                    }
                  ]
                }
              ]
            }
            """u8);

        var rendered = Encoding.UTF8.GetString(theme.Render(
            new OhMyPoshPromptContext("dev-box", "alice", "/work/demo", 1)));

        StringAssert.Contains(rendered, "\u001b[38;2;137;180;250m");
        StringAssert.Contains(rendered, "\u001b[48;2;172;176;190m");
        Assert.IsTrue(theme.UsesPowerlineGlyphs);
    }

    [TestMethod]
    public void Parse_UsesDirectHexWithoutPalette()
    {
        var theme = OhMyPoshTheme.Parse(
            "direct",
            """
            {
              "blocks": [
                {
                  "segments": [
                    {
                      "type": "text",
                      "style": "plain",
                      "foreground": "#123456",
                      "template": "direct"
                    }
                  ]
                }
              ]
            }
            """u8);

        var rendered = Encoding.UTF8.GetString(theme.Render(
            new OhMyPoshPromptContext("dev-box", "alice", "/work/demo", 1)));

        StringAssert.Contains(rendered, "\u001b[38;2;18;52;86m");
    }

    [TestMethod]
    public void Parse_UsesStandardBrightAnsiColors()
    {
        var theme = OhMyPoshTheme.Parse(
            "named",
            """
            {
              "blocks": [
                {
                  "segments": [
                    {
                      "type": "text",
                      "style": "plain",
                      "foreground": "lightgreen",
                      "template": "bright"
                    }
                  ]
                }
              ]
            }
            """u8);

        var rendered = Encoding.UTF8.GetString(theme.Render(
            new OhMyPoshPromptContext("dev-box", "alice", "/work/demo", 1)));

        StringAssert.Contains(rendered, "\u001b[38;2;0;255;0m");
    }

    [TestMethod]
    public void Parse_IgnoresUnknownAndCyclicPaletteReferences()
    {
        var cases = new[]
                 {
                     (
                         Json: """
                     {
                       "blocks": [{
                         "segments": [{
                           "type": "text",
                           "foreground": "p:missing",
                           "template": "unknown"
                         }]
                       }]
                     }
                     """,
                         Text: "unknown"),
                     (
                         Json: """
                     {
                       "palette": {
                         "a": "p:b",
                         "b": "p:a"
                       },
                       "blocks": [{
                         "segments": [{
                           "type": "text",
                           "foreground": "p:a",
                           "template": "cycle"
                         }]
                       }]
                     }
                     """,
                         Text: "cycle"),
                     (
                         Json: """
                     {
                       "palette": {
                         "a": "not-a-color"
                       },
                       "blocks": [{
                         "segments": [{
                           "type": "text",
                           "foreground": "p:a",
                           "template": "invalid"
                         }]
                       }]
                     }
                     """,
                         Text: "invalid"),
                     (
                         Json: """
                     {
                       "palette": {
                         "0": "p:1",
                         "1": "p:2",
                         "2": "p:3",
                         "3": "p:4",
                         "4": "p:5",
                         "5": "p:6",
                         "6": "p:7",
                         "7": "p:8",
                         "8": "p:9",
                         "9": "#123456"
                       },
                       "blocks": [{
                         "segments": [{
                           "type": "text",
                           "foreground": "p:0",
                           "template": "deep"
                         }]
                       }]
                     }
                     """,
                         Text: "deep"),
                 };

        foreach (var item in cases)
        {
            var theme = OhMyPoshTheme.Parse(
                "invalid-reference",
                Encoding.UTF8.GetBytes(item.Json));
            var rendered = Encoding.UTF8.GetString(theme.Render(
                new OhMyPoshPromptContext(
                    "dev-box",
                    "alice",
                    "/work/demo",
                    1)));

            StringAssert.Contains(rendered, item.Text);
            Assert.IsFalse(rendered.Contains("38;2;", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public void Parse_SkipsMalformedPaletteEntryBeforeResolvingLaterReference()
    {
        var theme = OhMyPoshTheme.Parse(
            "partial-palette",
            """
            {
              "palette": {
                "non-string": 42,
                "": "p:missing",
                "blue": "p:base",
                "base": "#89B4FA"
              },
              "blocks": [{
                "segments": [{
                  "type": "text",
                  "foreground": "p:blue",
                  "template": "partial"
                }]
              }]
            }
            """u8);

        var rendered = Encoding.UTF8.GetString(theme.Render(
            new OhMyPoshPromptContext("dev-box", "alice", "/work/demo", 1)));

        StringAssert.Contains(rendered, "partial");
        StringAssert.Contains(rendered, "\u001b[38;2;137;180;250m");
    }

    [TestMethod]
    public void Parse_PowerlineGlyphFlagRequiresResolvedBackgroundOnSameSegment()
    {
        var theme = OhMyPoshTheme.Parse(
            "mismatch",
            """
            {
              "blocks": [
                {
                  "segments": [
                    {
                      "type": "text",
                      "style": "powerline",
                      "powerline_symbol": ">",
                      "background": "p:missing",
                      "template": "first"
                    },
                    {
                      "type": "text",
                      "style": "plain",
                      "background": "#123456",
                      "template": "second"
                    }
                  ]
                }
              ]
            }
            """u8);

        Assert.IsFalse(theme.UsesPowerlineGlyphs);
    }

    [TestMethod]
    public void Transform_ReplacesPromptAndKeepsInputBoundary()
    {
        var transformer = new LocalPromptTransformer(LoadTheme("simple"), "dev-box", "alice");
        var input = "\u001b]7;file://dev-box/work/demo\u0007" +
                    "\u001b]133;D;1\u0007" +
                    "\u001b]133;A\u0007" +
                    "alice@dev-box:~/demo$ " +
                    "\u001b]133;B\u0007";

        var output = Encoding.UTF8.GetString(
            transformer.Transform(Encoding.UTF8.GetBytes(input)));

        StringAssert.Contains(output, "dev-box");
        StringAssert.Contains(output, "/work/demo");
        StringAssert.Contains(output, "\u001b]133;B\u0007");
        Assert.IsFalse(output.Contains("alice@dev-box:~/demo$", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Transform_FlushesOriginalPromptWhenBIsMissingAndDArrives()
    {
        var transformer = new LocalPromptTransformer(LoadTheme("simple"), "dev-box", "alice");
        var input = "\u001b]133;A\u0007alice@dev-box:~/demo$ \u001b]133;D;0\u0007";

        var output = Encoding.UTF8.GetString(
            transformer.Transform(Encoding.UTF8.GetBytes(input)));

        StringAssert.Contains(output, "alice@dev-box:~/demo$");
        StringAssert.Contains(output, "\u001b]133;D;0\u0007");
        Assert.IsFalse(output.Contains("dev-box /work/demo", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Transform_FlushesOriginalPromptOnCommandBoundaryOrNewLine()
    {
        var transformer = new LocalPromptTransformer(LoadTheme("simple"), "dev-box", "alice");
        var input = "\u001b]133;A\u0007prompt \u001b]133;C\u0007echo ok\r\n";

        var output = Encoding.UTF8.GetString(
            transformer.Transform(Encoding.UTF8.GetBytes(input)));

        StringAssert.Contains(output, "prompt ");
        StringAssert.Contains(output, "\u001b]133;C\u0007");
        StringAssert.Contains(output, "echo ok\r\n");
    }

    [TestMethod]
    public void Transform_PassesBAndOrdinaryOutputThroughWithoutA()
    {
        var transformer = new LocalPromptTransformer(LoadTheme("simple"), "dev-box", "alice");
        const string input = "\u001b]133;B\u0007plain output\r\n";

        var output = transformer.Transform(Encoding.UTF8.GetBytes(input));

        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(input), output);
    }

    [TestMethod]
    public void Transform_FlushPendingPreservesIncompletePromptBeforeSwitch()
    {
        var transformer = new LocalPromptTransformer(
            LoadTheme("simple"),
            "dev-box",
            "alice");
        const string prompt = "\u001b]133;A\u0007alice@dev-box:~/demo$ ";

        _ = transformer.Transform(Encoding.UTF8.GetBytes(prompt));
        var pending = transformer.FlushPending();

        StringAssert.Contains(
            Encoding.UTF8.GetString(pending),
            "alice@dev-box:~/demo$ ");
        Assert.AreEqual(0, transformer.FlushPending().Length);
    }

    [TestMethod]
    public void Store_DefaultUsesEmbeddedThemesAndExplicitDirectoryRemainsFileOnly()
    {
        using var temp = new TempDirectory();
        var cache = Path.Combine(temp.Path, "cache");
        var store = OhMyPoshThemeStore.CreateDefault(cache);

        Assert.IsNull(store.BuiltInDirectory);
        foreach (var key in new[] { "simple", "powerline" })
        {
            var theme = store.TryLoad(key);
            Assert.IsNotNull(theme);
            var rendered = Encoding.UTF8.GetString(theme.Render(
                new OhMyPoshPromptContext("embedded-host", "alice", "/work", 1)));
            StringAssert.Contains(rendered, "embedded-host");
            Assert.ThrowsExactly<InvalidOperationException>(() => store.ResolveThemeFile(key));
        }

        Assert.IsFalse(Directory.Exists(cache));
        Assert.AreEqual(Path.Combine(cache, "aurora.omp.json"), store.ResolveThemeFile("download:aurora"));

        var builtIn = Path.Combine(temp.Path, "built-in");
        var fileStore = new OhMyPoshThemeStore(builtIn, cache);
        Assert.IsNull(fileStore.TryLoad("simple"));
        Directory.CreateDirectory(builtIn);
        var themePath = Path.Combine(builtIn, "simple.omp.json");
        File.WriteAllText(themePath,
            """{"blocks":[{"segments":[{"type":"text","template":"custom-file-theme"}]}]}""");

        var customTheme = fileStore.TryLoad("simple");
        Assert.IsNotNull(customTheme);
        Assert.AreEqual(themePath, fileStore.ResolveThemeFile("simple"));
        StringAssert.Contains(Encoding.UTF8.GetString(customTheme.Render(
            new OhMyPoshPromptContext("embedded-host", "alice", "/work", 1))), "custom-file-theme");
    }

    [TestMethod]
    public async Task Store_DownloadsOnlyValidatedOfficialThemeToCache()
    {
        using var temp = new TempDirectory();
        var builtIn = Path.Combine(AppContext.BaseDirectory, "Assets", "OhMyPosh");
        var body = File.ReadAllBytes(Path.Combine(builtIn, "simple.omp.json"));
        var store = new OhMyPoshThemeStore(
            builtIn,
            Path.Combine(temp.Path, "cache"),
            new HttpClient(new StubHandler(HttpStatusCode.OK, body)));

        var theme = await store.DownloadAsync("aurora");

        Assert.AreEqual("download:aurora", theme.Name);
        Assert.IsNotNull(store.TryLoad("download:aurora"));
        Assert.IsTrue(File.Exists(Path.Combine(store.CacheDirectory, "aurora.omp.json")));
        Assert.ThrowsExactly<ArgumentException>(() => store.ResolveThemeFile("download:../secret"));
    }

    [TestMethod]
    public async Task Store_RejectsInvalidOrOversizedResponseAndKeepsExistingFile()
    {
        using var temp = new TempDirectory();
        var cache = Path.Combine(temp.Path, "cache");
        Directory.CreateDirectory(cache);
        var target = Path.Combine(cache, "aurora.omp.json");
        await File.WriteAllTextAsync(target, "{\"blocks\":[{}]}");
        var original = await File.ReadAllTextAsync(target);
        var builtIn = Path.Combine(AppContext.BaseDirectory, "Assets", "OhMyPosh");

        var invalid = new OhMyPoshThemeStore(
            builtIn,
            cache,
            new HttpClient(new StubHandler(HttpStatusCode.OK, "{}"u8.ToArray())));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => invalid.DownloadAsync("aurora"));

        Assert.AreEqual(original, await File.ReadAllTextAsync(target));

        var oversized = new OhMyPoshThemeStore(
            builtIn,
            cache,
            new HttpClient(new StubHandler(
                HttpStatusCode.OK,
                new byte[OhMyPoshThemeStore.MaximumThemeBytes + 1])));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => oversized.DownloadAsync("aurora"));
        Assert.AreEqual(original, await File.ReadAllTextAsync(target));
    }

    private static OhMyPoshTheme LoadTheme(string name) =>
        OhMyPoshTheme.Parse(
            name,
            File.ReadAllBytes(Path.Combine(
                AppContext.BaseDirectory,
                "Assets",
                "OhMyPosh",
                name + ".omp.json")));

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly byte[] _body;

        public StubHandler(HttpStatusCode status, byte[] body)
        {
            _status = status;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new ByteArrayContent(_body),
            });
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("remote-omp-test").FullName;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }
}
