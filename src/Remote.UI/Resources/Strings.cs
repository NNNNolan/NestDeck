using System.Globalization;
using System.Resources;

namespace Remote.UI.Resources;

public static class Strings
{
    private static readonly ResourceManager Manager =
        new("Remote.UI.Resources.Strings", typeof(Strings).Assembly);

    public static CultureInfo Culture { get; private set; } = CultureInfo.CurrentUICulture;

    public static event EventHandler? CultureChanged;

    public static void UseCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        Culture = culture;
        LocalizedText.RefreshAll();
        LocalizedObservableObject.RefreshLocalization();
        CultureChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string Get(string key)
    {
        return Get(key, Culture);
    }

    public static string Get(string key, CultureInfo culture)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(culture);
        return Manager.GetString(key, culture)
            ?? throw new MissingManifestResourceException($"Missing UI string '{key}' for '{culture.Name}'.");
    }

    public static string Format(string key, params object?[] arguments)
    {
        return string.Format(Culture, Get(key), arguments);
    }
}
