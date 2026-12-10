using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Remote.Core.Files;

namespace Remote.UI.Models.Sftp;

public enum SftpFileSymbol
{
    Link,
    Folder,
    Archive,
    Image,
    Description,
    Draft,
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

        return Path.GetExtension(entry.Name).ToLowerInvariant() switch
        {
            ".zip" or ".tar" or ".gz" or ".7z" => SftpFileSymbol.Archive,
            ".png" or ".jpg" or ".jpeg" or ".svg" or ".webp" => SftpFileSymbol.Image,
            ".txt" or ".md" or ".log" or ".json" or ".yaml" or ".yml" =>
                SftpFileSymbol.Description,
            _ => SftpFileSymbol.Draft,
        };
    }

    public static string ResourceKey(SftpFileSymbol symbol) => symbol switch
    {
        SftpFileSymbol.Link => "MaterialLink",
        SftpFileSymbol.Folder => "MaterialFolder",
        SftpFileSymbol.Archive => "MaterialArchive",
        SftpFileSymbol.Image => "MaterialImage",
        SftpFileSymbol.Description => "MaterialDescription",
        SftpFileSymbol.Draft => "MaterialDraft",
        _ => throw new ArgumentOutOfRangeException(nameof(symbol), symbol, null),
    };

    public static Geometry GetGeometry(SftpFileSymbol symbol)
    {
        var key = ResourceKey(symbol);
        return Shapes.Loaded[key] as Geometry
            ?? throw new InvalidOperationException($"Missing Material Symbol '{key}'.");
    }

    public static PathIcon CreateIcon(FileEntry entry)
    {
        var symbol = For(entry);
        var icon = new PathIcon
        {
            Data = GetGeometry(symbol),
            Width = 16,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        icon.Bind(
            PathIcon.ForegroundProperty,
            new DynamicResourceExtension(
                symbol == SftpFileSymbol.Folder ? "Blue" : "Muted"));
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        return icon;
    }
}
