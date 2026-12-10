using System.ComponentModel;

namespace Remote.UI.Resources;

public sealed class LocalizedText : INotifyPropertyChanged
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LocalizedText> Values =
        new(StringComparer.Ordinal);

    private LocalizedText(string key)
    {
        Key = key;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; }

    public string Value => Strings.Get(Key);

    public static LocalizedText For(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        lock (Gate)
        {
            if (!Values.TryGetValue(key, out var value))
            {
                value = new LocalizedText(key);
                Values.Add(key, value);
            }

            return value;
        }
    }

    internal static void RefreshAll()
    {
        LocalizedText[] values;
        lock (Gate)
        {
            values = Values.Values.ToArray();
        }

        foreach (var value in values)
        {
            value.PropertyChanged?.Invoke(
                value,
                new PropertyChangedEventArgs(nameof(Value)));
        }
    }
}
