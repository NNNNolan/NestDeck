using Avalonia.Input;

namespace Remote.UI.Models.Launcher;

public enum QuickLauncherKeyAction
{
    None,
    Previous,
    Next,
    Commit,
    Cancel
}

public static class QuickLauncherKeyRouter
{
    public static QuickLauncherKeyAction Route(
        Key key,
        KeyModifiers modifiers,
        bool isComposing)
    {
        if (isComposing || modifiers != KeyModifiers.None)
        {
            return QuickLauncherKeyAction.None;
        }

        return key switch
        {
            Key.Up => QuickLauncherKeyAction.Previous,
            Key.Down => QuickLauncherKeyAction.Next,
            Key.Enter => QuickLauncherKeyAction.Commit,
            Key.Escape => QuickLauncherKeyAction.Cancel,
            _ => QuickLauncherKeyAction.None
        };
    }
}

public static class QuickLauncherShortcut
{
    public static bool Matches(
        Key key,
        KeyModifiers modifiers,
        bool isComposing)
    {
        return !isComposing &&
               key == Key.M &&
               modifiers == KeyModifiers.Alt;
    }
}
