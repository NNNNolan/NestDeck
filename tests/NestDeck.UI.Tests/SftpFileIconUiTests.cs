using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NestDeck.Core.Files;
using NestDeck.Models.Sftp;
using NestDeck.Styles;
using MediaPath = Avalonia.Controls.Shapes.Path;

namespace NestDeck.UI.Tests;

[TestClass]
public sealed class SftpFileIconUiTests
{
    private static readonly (string Name, FileEntryKind Kind, SftpFileSymbol Symbol)[]
        IconCases =
        [
            ("config.d", FileEntryKind.Directory, SftpFileSymbol.Folder),
            ("appsettings.json", FileEntryKind.File, SftpFileSymbol.Config),
            ("Dockerfile", FileEntryKind.File, SftpFileSymbol.Config),
            ("README.md", FileEntryKind.File, SftpFileSymbol.Description),
            ("release.tar.gz", FileEntryKind.File, SftpFileSymbol.Archive),
            ("Main.cs", FileEntryKind.File, SftpFileSymbol.Code),
            ("photo.png", FileEntryKind.File, SftpFileSymbol.Image),
            ("README-link.md", FileEntryKind.SymbolicLink, SftpFileSymbol.Link),
            ("server.bin", FileEntryKind.File, SftpFileSymbol.Draft),
        ];

    [TestMethod]
    public void FileIcons_ClassifyCommonTypesConsistently()
    {
        foreach (var (name, kind, expected) in IconCases)
        {
            Assert.AreEqual(
                expected,
                SftpFileSymbols.For(Entry(name, kind)),
                $"The icon mapping for '{name}' changed.");
        }

        Assert.AreEqual(
            SftpFileSymbol.Config,
            SftpFileSymbols.For(Entry("service.yaml", FileEntryKind.File)),
            "Configuration file extensions should share one category.");
        Assert.AreEqual(
            SftpFileSymbol.Code,
            SftpFileSymbols.For(Entry("terminal.ts", FileEntryKind.File)),
            "Code file extensions should share one category.");
    }

    [TestMethod]
    public void FileIcons_PreserveExistingSymbolValues()
    {
        Assert.AreEqual(0, (int)SftpFileSymbol.Link);
        Assert.AreEqual(1, (int)SftpFileSymbol.Folder);
        Assert.AreEqual(2, (int)SftpFileSymbol.Archive);
        Assert.AreEqual(3, (int)SftpFileSymbol.Image);
        Assert.AreEqual(4, (int)SftpFileSymbol.Description);
        Assert.AreEqual(5, (int)SftpFileSymbol.Draft);
        Assert.AreEqual(6, (int)SftpFileSymbol.Config);
        Assert.AreEqual(7, (int)SftpFileSymbol.Code);
        Assert.AreEqual(
            "MaterialDraft",
            SftpFileSymbols.ResourceKey(SftpFileSymbol.Draft));
    }

    [DataTestMethod]
    [DataRow(false, "light")]
    [DataRow(true, "dark")]
    public async Task FileIcons_RenderDistinctFullColorMaterialSymbolsAtSixteenPixels(
        bool dark,
        string theme)
    {
        var screenshotDirectory = Path.Combine(
            FindRepositoryRoot(),
            "artifacts",
            "ui-snapshots");
        Directory.CreateDirectory(screenshotDirectory);

        await UiTestRunner.RunAsync(() =>
        {
            Palette.Apply(dark);
            var rows = new StackPanel
            {
                Spacing = 8,
            };
            foreach (var (name, kind, symbol) in IconCases)
            {
                var icon = SftpFileSymbols.CreateIcon(Entry(name, kind));
                icon.Name = symbol.ToString();
                var row = new Grid
                {
                    Width = 300,
                    ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                    ColumnSpacing = 10,
                };
                row.Children.Add(icon);
                var nameLabel = new TextBlock
                {
                    Text = name,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                };
                Grid.SetColumn(nameLabel, 1);
                row.Children.Add(nameLabel);
                var symbolLabel = new TextBlock
                {
                    Text = symbol.ToString(),
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                };
                Grid.SetColumn(symbolLabel, 2);
                row.Children.Add(symbolLabel);
                rows.Children.Add(row);
            }

            var window = new Window
            {
                Width = 360,
                Height = 390,
                Background = Application.Current?.Resources["Raised"] as IBrush,
                Content = new Border
                {
                    Padding = new Avalonia.Thickness(20),
                    Child = rows,
                },
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var icons = window.GetVisualDescendants()
                    .OfType<Viewbox>()
                    .Where(control => control.Classes.Contains("file-type-icon"))
                    .ToArray();
                Assert.AreEqual(
                    IconCases.Length,
                    icons.Length,
                    "Every sample row should render one file icon.");

                foreach (var icon in icons)
                {
                    var canvas = icon.Child as Canvas;
                    Assert.IsNotNull(canvas);
                    Assert.AreEqual(
                        2,
                        canvas.Children.Count,
                        "The icon should contain only its two outline layers.");
                    var primary = icon.GetVisualDescendants()
                        .OfType<MediaPath>()
                        .Single(control =>
                            control.Classes.Contains("file-type-primary"));
                    var accent = icon.GetVisualDescendants()
                        .OfType<MediaPath>()
                        .Single(control =>
                            control.Classes.Contains("file-type-accent"));
                    Assert.IsNotNull(primary.Data);
                    Assert.IsNotNull(accent.Data);
                    Assert.AreNotEqual(
                        SolidColor(primary.Fill),
                        SolidColor(accent.Fill),
                        "Each Material Symbol should combine two colors inside its outline.");
                }

                var folderIcon = icons.Single(icon =>
                    icon.Name == nameof(SftpFileSymbol.Folder));
                var folderPrimary = folderIcon.GetVisualDescendants()
                    .OfType<MediaPath>()
                    .Single(path =>
                        path.Classes.Contains("file-type-primary"));
                var folderAccent = folderIcon.GetVisualDescendants()
                    .OfType<MediaPath>()
                    .Single(path =>
                        path.Classes.Contains("file-type-accent"));
                Assert.IsNotNull(folderAccent.Data);
                Assert.IsTrue(
                    folderAccent.Data.Bounds.Height >= 400,
                    "The folder detail should fill the front face.");
                Assert.AreEqual(
                    SolidColor(
                        Application.Current?.Resources["Folder"] as IBrush),
                    SolidColor(folderPrimary.Fill),
                    "The folder outline should use the dedicated folder color.");
                Assert.AreEqual(
                    SolidColor(
                        Application.Current?.Resources["FolderHighlight"] as IBrush),
                    SolidColor(folderAccent.Fill),
                    "The folder detail should use the dedicated highlight color.");

                using var frame = window.CaptureRenderedFrame()
                    ?? throw new AssertFailedException(
                        "The file icon sample did not render.");
                var path = Path.Combine(
                    screenshotDirectory,
                    $"file-icons-16px-{theme}.png");
                frame.Save(path);
                Assert.IsTrue(
                    new FileInfo(path).Length > 1_024,
                    "The file icon sample should contain rendered content.");
            }
            finally
            {
                window.Close();
            }

            return Task.CompletedTask;
        });
    }

    private static Color SolidColor(IBrush? brush)
    {
        Assert.IsTrue(
            brush is ISolidColorBrush,
            "The rendered file icon color was not a solid brush.");
        return ((ISolidColorBrush)brush!).Color;
    }

    private static FileEntry Entry(string name, FileEntryKind kind)
    {
        return new FileEntry(
            $"/srv/app/{name}",
            name,
            kind,
            4_096,
            new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero),
            kind == FileEntryKind.Directory
                ? "drwxr-xr-x"
                : "-rw-r--r--",
            1000);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NestDeck.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            "Could not find the repository root.");
    }
}
