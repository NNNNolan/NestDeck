using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Remote.UI.Assets.MaterialSymbols;

public sealed partial class FileIconGeometries : ResourceDictionary
{
    public FileIconGeometries()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
