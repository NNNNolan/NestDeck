using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;

namespace Remote.UI.Models.Launcher;

public static class LauncherPreedit
{
    public static bool HasPreeditText(Visual? root)
    {
        if (root is null)
        {
            return false;
        }

        if (root is TextPresenter presenter)
        {
            return !string.IsNullOrEmpty(presenter.PreeditText);
        }

        return root
            .GetVisualDescendants()
            .OfType<TextPresenter>()
            .Any(candidate => !string.IsNullOrEmpty(candidate.PreeditText));
    }
}
