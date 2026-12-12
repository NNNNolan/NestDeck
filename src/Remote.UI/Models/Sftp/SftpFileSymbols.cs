using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Remote.Core.Files;
using MediaPath = Avalonia.Controls.Shapes.Path;
using Shape = Avalonia.Controls.Shapes.Shape;

namespace Remote.UI.Models.Sftp;

public enum SftpFileSymbol
{
    Link,
    Folder,
    Archive,
    Image,
    Description,
    Draft,
    Config,
    Code,
}

public static class SftpFileSymbols
{
    private static readonly ResourceInclude Shapes = new(new Uri("avares://Remote.UI/"))
    {
        Source = new Uri(
            "avares://Remote.UI/Assets/MaterialSymbols/FileIconGeometries.axaml")
    };

    public static SftpFileSymbol For(FileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind == FileEntryKind.SymbolicLink)
        {
            return SftpFileSymbol.Link;
        }

        if (entry.Kind == FileEntryKind.Directory)
        {
            return SftpFileSymbol.Folder;
        }

        if (entry.Kind != FileEntryKind.File)
        {
            return SftpFileSymbol.Draft;
        }

        var name = entry.Name.ToLowerInvariant();
        if (name is
            ".editorconfig" or
            ".env" or
            ".gitattributes" or
            ".gitignore" or
            "cmakelists.txt" or
            "dockerfile" or
            "makefile")
        {
            return SftpFileSymbol.Config;
        }

        if (name is
            "changelog" or
            "changelog.md" or
            "copying" or
            "license" or
            "license.md" or
            "readme" or
            "readme.md")
        {
            return SftpFileSymbol.Description;
        }

        return Path.GetExtension(name) switch
        {
            ".conf" or ".config" or ".env" or ".ini" or ".json" or
                ".mod" or ".plist" or ".properties" or ".toml" or ".xml" or
                ".yaml" or ".yml" =>
                SftpFileSymbol.Config,
            ".7z" or ".bz2" or ".gz" or ".rar" or ".tar" or ".tgz" or
                ".xz" or ".zip" or ".zst" =>
                SftpFileSymbol.Archive,
            ".avif" or ".bmp" or ".gif" or ".heic" or ".ico" or ".jpeg" or
                ".jpg" or ".png" or ".svg" or ".tif" or ".tiff" or ".webp" =>
                SftpFileSymbol.Image,
            ".bash" or ".c" or ".cc" or ".cmd" or ".cpp" or ".cs" or
                ".css" or ".cxx" or ".dart" or ".fish" or ".fs" or ".go" or
                ".h" or ".htm" or ".html" or ".hpp" or ".java" or ".js" or
                ".jsx" or ".kt" or ".kts" or ".less" or ".lua" or ".mjs" or
                ".php" or ".ps1" or ".psm1" or ".py" or ".rb" or ".rs" or
                ".sass" or ".scss" or ".sh" or ".sql" or ".svelte" or
                ".swift" or ".ts" or ".tsx" or ".vb" or ".vue" or ".zsh" =>
                SftpFileSymbol.Code,
            ".csv" or ".doc" or ".docx" or ".log" or ".markdown" or ".md" or
                ".odt" or ".pdf" or ".rst" or ".rtf" or ".txt" =>
                SftpFileSymbol.Description,
            _ => SftpFileSymbol.Draft,
        };
    }

    public static string ResourceKey(SftpFileSymbol symbol) => symbol switch
    {
        SftpFileSymbol.Link => "MaterialLink",
        SftpFileSymbol.Folder => "MaterialFolder",
        SftpFileSymbol.Config => "MaterialSettings",
        SftpFileSymbol.Archive => "MaterialArchive",
        SftpFileSymbol.Image => "MaterialImage",
        SftpFileSymbol.Description => "MaterialDescription",
        SftpFileSymbol.Draft => "MaterialDraft",
        SftpFileSymbol.Code => "MaterialCode",
        _ => throw new ArgumentOutOfRangeException(nameof(symbol), symbol, null),
    };

    private static string AccentResourceKey(SftpFileSymbol symbol) =>
        symbol switch
        {
            SftpFileSymbol.Link => "MaterialLinkAccent",
            SftpFileSymbol.Folder => "MaterialFolderAccent",
            SftpFileSymbol.Config => "MaterialSettingsAccent",
            SftpFileSymbol.Archive => "MaterialArchiveAccent",
            SftpFileSymbol.Image => "MaterialImageAccent",
            SftpFileSymbol.Description => "MaterialDescriptionAccent",
            SftpFileSymbol.Draft => "MaterialDraftAccent",
            SftpFileSymbol.Code => "MaterialCodeAccent",
            _ => throw new ArgumentOutOfRangeException(nameof(symbol), symbol, null),
        };

    public static Geometry GetGeometry(SftpFileSymbol symbol)
    {
        var key = ResourceKey(symbol);
        return Shapes.Loaded[key] as Geometry
            ?? throw new InvalidOperationException($"Missing Material Symbol '{key}'.");
    }

    private static Geometry GetAccentGeometry(SftpFileSymbol symbol)
    {
        var key = AccentResourceKey(symbol);
        return Shapes.Loaded[key] as Geometry
            ?? throw new InvalidOperationException($"Missing Material Symbol '{key}'.");
    }

    public static Control CreateIcon(FileEntry entry) =>
        CreateIcon(For(entry));

    public static Control CreateIcon(SftpFileSymbol symbol)
    {
        var glyph = new Canvas
        {
            Width = 960,
            Height = 960,
            ClipToBounds = true,
        };
        glyph.Children.Add(CreatePath(
            GetGeometry(symbol),
            PrimaryColorKey(symbol),
            "file-type-primary"));
        glyph.Children.Add(CreatePath(
            GetAccentGeometry(symbol),
            DetailColorKey(symbol),
            "file-type-accent"));

        var icon = new Viewbox
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Child = glyph,
            IsHitTestVisible = false,
        };
        icon.Classes.Add("file-type-icon");
        AutomationProperties.SetAccessibilityView(
            icon,
            AccessibilityView.Raw);
        return icon;
    }

    private static MediaPath CreatePath(
        Geometry geometry,
        string colorKey,
        string className)
    {
        var path = new MediaPath
        {
            Data = geometry,
            RenderTransform = new TranslateTransform(0, 960),
            IsHitTestVisible = false,
        };
        path.Classes.Add(className);
        path.Bind(
            Shape.FillProperty,
            new DynamicResourceExtension(colorKey));
        AutomationProperties.SetAccessibilityView(
            path,
            AccessibilityView.Raw);
        return path;
    }

    private static string PrimaryColorKey(SftpFileSymbol symbol) =>
        symbol switch
        {
            SftpFileSymbol.Link => "Blue",
            SftpFileSymbol.Folder => "Folder",
            SftpFileSymbol.Config => "Amber",
            SftpFileSymbol.Archive => "Amber",
            SftpFileSymbol.Image => "Success",
            SftpFileSymbol.Description => "Lavender",
            SftpFileSymbol.Draft => "Muted",
            SftpFileSymbol.Code => "Accent",
            _ => throw new ArgumentOutOfRangeException(nameof(symbol), symbol, null),
        };

    private static string DetailColorKey(SftpFileSymbol symbol) =>
        symbol switch
        {
            SftpFileSymbol.Link => "Lavender",
            SftpFileSymbol.Folder => "FolderHighlight",
            SftpFileSymbol.Config => "Blue",
            SftpFileSymbol.Archive => "Danger",
            SftpFileSymbol.Image => "Lavender",
            SftpFileSymbol.Description => "Amber",
            SftpFileSymbol.Draft => "Accent",
            SftpFileSymbol.Code => "Amber",
            _ => throw new ArgumentOutOfRangeException(nameof(symbol), symbol, null),
        };
}
