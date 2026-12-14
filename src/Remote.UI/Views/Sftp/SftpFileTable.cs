using Remote.UI.ViewModels.Sftp;
using TKCode.Arc;

namespace Remote.UI.Views.Sftp;

internal static class SftpFileTable
{
    internal static void SetFiles(this Table table, IReadOnlyList<SftpFileItemViewModel>? files)
    {
        if (table.IsSelectable && table.ItemsSource is IReadOnlyList<SftpFileItemViewModel> previous &&
            previous.Count > (files?.Count ?? 0))
        {
            table.IsSelectable = false;
            table.IsSelectable = true;
        }

        table.ItemsSource = files;
    }
}
