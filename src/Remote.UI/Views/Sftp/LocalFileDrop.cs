using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace Remote.UI.Views.Sftp;

internal static class LocalFileDrop
{
    public static UploadSourceSelection Read(
        IDataTransfer dataTransfer)
    {
        ArgumentNullException.ThrowIfNull(dataTransfer);
        var files = dataTransfer.TryGetFiles();
        if (files is not { Length: > 0 })
        {
            return new UploadSourceSelection([], 0);
        }

        var paths = new List<string>(files.Length);
        var rejected = 0;
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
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
