using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Remote.UI.Models.Sftp;

namespace Remote.UI.Views.Sftp;

internal enum UploadSourceKind
{
    Files,
    Folders,
}

internal sealed record UploadSourceSelection(
    IReadOnlyList<string> Paths,
    int RejectedCount)
{
    public bool HasRejectedSources => RejectedCount > 0;
}

internal static class UploadPicker
{
    public static async Task<UploadSourceSelection> PickAsync(
        TopLevel? topLevel,
        UploadSourceKind kind)
    {
        var provider = topLevel?.StorageProvider;
        if (provider is null)
        {
            return new UploadSourceSelection([], 0);
        }

        IStorageItem[] items;
        if (kind == UploadSourceKind.Files)
        {
            var files = await provider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = UploadText.FilesTitle,
                    AllowMultiple = true,
                    FileTypeFilter = [FilePickerFileTypes.All],
                });
            items = files.Cast<IStorageItem>().ToArray();
        }
        else
        {
            var folders = await provider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = UploadText.FolderTitle,
                    AllowMultiple = true,
                });
            items = folders.Cast<IStorageItem>().ToArray();
        }

        var paths = new List<string>(items.Length);
        var rejected = 0;
        foreach (var item in items)
        {
            var path = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                paths.Add(path);
            }
            else
            {
                rejected++;
            }
        }

        return new UploadSourceSelection(paths, rejected);
    }
}
