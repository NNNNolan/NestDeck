using NestDeck.Ssh.OhMyPosh;
using NestDeck.Models.Settings;

namespace NestDeck.ViewModels.Sessions;

public sealed partial class SshSessionTabViewModel
{
    private string _promptTheme = AppearancePreferences.NativePromptTheme;

    internal string PromptTheme => _promptTheme;

    internal OhMyPoshTheme? LoadPromptTheme() =>
        _promptTheme == AppearancePreferences.NativePromptTheme ? null : _promptThemes?.TryLoad(_promptTheme);

    internal void SetPromptTheme(string theme)
    {
        _promptTheme = string.IsNullOrWhiteSpace(theme)
            ? AppearancePreferences.NativePromptTheme
            : theme;
        var selected = LoadPromptTheme();
        foreach (var pane in Panes)
        {
            pane.SetPromptTheme(selected);
        }
    }
}
