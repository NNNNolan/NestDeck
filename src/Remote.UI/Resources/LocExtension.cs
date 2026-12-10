using Avalonia.Data;
using Avalonia.Markup.Xaml;

namespace Remote.UI.Resources;

public sealed class LocExtension : MarkupExtension
{
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        return new Binding(nameof(LocalizedText.Value))
        {
            Source = LocalizedText.For(Key)
        };
    }
}
