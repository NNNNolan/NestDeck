using System.Globalization;
using NestDeck.Core.Files;
using NestDeck.Models.Sftp;

namespace NestDeck.ViewModels.Sftp;

public sealed class SftpFileItemViewModel : LocalizedObservableObject
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB"];

    public SftpFileItemViewModel(FileEntry entry)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
    }

    public FileEntry Entry { get; }

    public string Name => Entry.Name;

    public string Path => Entry.Path;

    public FileEntryKind Kind => Entry.Kind;

    public bool IsDirectory => Kind == FileEntryKind.Directory;

    public string ModifiedText => Entry.LastWriteTimeUtc is { } modified
        ? modified.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture)
        : string.Empty;

    public string SizeText => Kind == FileEntryKind.File
        ? FormatBytes(Entry.Size)
        : string.Empty;

    public string Permissions => Entry.Permissions ?? string.Empty;

    public string Owner => Entry.UserId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    public SftpFileSymbol Symbol => SftpFileSymbols.For(Entry);

    public string KindText => SftpText.Kind(Kind);

    public string AccessibleName => SftpText.ItemAccessible(Name, KindText);

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return string.Empty;
        }

        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < SizeUnits.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} {SizeUnits[unit]}"
            : $"{value:0.#} {SizeUnits[unit]}";
    }
}
